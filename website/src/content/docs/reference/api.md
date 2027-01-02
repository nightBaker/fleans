---
title: REST API
description: HTTP endpoints exposed by Fleans.Api.
sidebar:
  order: 1
---

The examples use `http://localhost:8081`, the API address of the [Quick Start](/fleans/guides/quick-start/) bundle.
On your own deployment, use its API host.

## The calls you need most

```bash
# Deploy a process (needs jq to put the file into JSON)
jq -Rs '{BpmnXml: .}' my-process.bpmn | curl -X POST http://localhost:8081/Definitions/deploy \
  -H "Content-Type: application/json" -d @-

# Start an instance, with variables
curl -X POST http://localhost:8081/Execution/start -H "Content-Type: application/json" \
  -d '{"WorkflowId":"my-process","Variables":{"orderId":"42"}}'

# See where an instance is
curl http://localhost:8081/Instances/<workflowInstanceId>/state

# Send a message to the instance that waits for it
curl -X POST http://localhost:8081/Execution/message -H "Content-Type: application/json" \
  -d '{"MessageName":"payment-received","CorrelationKey":"42"}'

# List the waiting user tasks, then complete one
curl http://localhost:8081/UserTasks
curl -X POST http://localhost:8081/UserTasks/<activityInstanceId>/claim -H "Content-Type: application/json" \
  -d '{"UserId":"alice"}'
curl -X POST http://localhost:8081/UserTasks/<activityInstanceId>/complete -H "Content-Type: application/json" \
  -d '{"UserId":"alice","Variables":{"approved":true}}'
```

With sign-in on, add `-H "Authorization: Bearer <token>"` to each call. Each endpoint also needs a
[role](/fleans/reference/authorization/#api-endpoints).

## All endpoints

- Requests are JSON. Property names are case-insensitive: `WorkflowId` and `workflowId` both work.
- Responses use camelCase. Paginated responses put their rows in `items`.

| Endpoint | Method | Body |
|---|---|---|
| `/Definitions/deploy` | POST | `{"BpmnXml":"<raw BPMN XML string>"}` |
| `/Definitions/disable` | POST | `{"ProcessDefinitionKey":"my-process"}` — stops the process key from starting new instances. See [Disabling and enabling a process](#disabling-and-enabling-a-process). |
| `/Definitions/enable` | POST | `{"ProcessDefinitionKey":"my-process"}` — lets the process key start instances again. |
| `/Execution/start` | POST | `{"WorkflowId":"process-id"}` or `{"WorkflowId":"process-id","Variables":{"key":"value"},"BusinessId":"order-123"}` — `BusinessId` is optional (see [Business id](#business-id)); send `"ProcessDefinitionId":"process-id:3:…"` in place of `WorkflowId` to start exactly that version (see [Starting a specific version](#starting-a-specific-version)); `Variables` is optional; when provided, the variables are merged into the root scope **before** the workflow starts (required for message event sub-processes that resolve correlation keys from variables at scope entry). Answers `200 {"workflowInstanceId":"guid"}`; `202` with the same body when the start outlasted the 30 s call timeout and may still be running — look the instance up by that id instead of retrying, which would start a second one |
| `/Execution/message` | POST | `{"MessageName":"...", "CorrelationKey":"...", "Variables":{}, "BusinessId":"...", "IdempotencyKey":"..."}` or `"CorrelationKeys":{"name":"value"}` in place of `CorrelationKey` — see [Scoping a message](#scoping-a-message-to-a-business-id). `BusinessId` is optional: a running instance receives the message only if it has that business id, and instances a message start event creates get it; a delivered message leaves the instance's business id unchanged. `IdempotencyKey` is optional and makes the request safe to retry — see [Retrying a message](#retrying-a-message) |
| `/Execution/signal` | POST | `{"SignalName":"..."}` — not deduplicated: a retry starts signal-start processes again |
| `/Execution/complete-activity` | POST | `{"WorkflowInstanceId":"guid", "ActivityId":"activity-id", "Variables":{}, "ActivityInstanceId":"guid"}` — `ActivityInstanceId` is optional; with it a repeated completion is ignored (external workers, see [External workers (gRPC)](/fleans/guides/external-workers/)) |
| `/Execution/fail-activity` | POST | `{"WorkflowInstanceId":"guid", "ActivityId":"activity-id", "ActivityInstanceId":"guid", "ErrorCode":"PAYMENT_DECLINED", "ErrorMessage":"...", "Variables":{}}` — fails the activity with a BPMN error; routes via an error boundary event if one matches |
| `/Execution/{workflowInstanceId}/activities/{activityInstanceId}/variables` | GET | *(none)* — The variables an active activity instance sees, read from the instance itself: `200` with one JSON object, `{"orderId":"42","amount":10}`; `404` `{"error":"The activity instance is not active"}` once it is no longer active. For workers holding a deferred task |
| `/Execution/evaluate-conditions` | POST | `{"WorkflowId":"process-id", "Variables":{"key":"value"}}` — Evaluates all conditional start events (or only those for the given `WorkflowId` if provided) against the supplied variables. `Variables` is required: without it, or with an empty object, the call returns `400` (`{"error":"Variables are required for condition evaluation"}`). Returns `{"startedInstanceIds":["guid",...], "errors":["..."]}`. `errors` is `null` unless one or more listeners failed during evaluation. |
| `/Instances/{instanceId}/state` | GET | *(none)* — Returns the current state snapshot for a specific workflow instance |
| `/Instances/purge` | POST | `{"CompletedBefore":"2026-07-01T00:00:00Z", "BatchSize":500, "MaxInstances":10000}` — Deletes instances that finished before the cutoff. Only `CompletedBefore` is required. See [Purge endpoint](#purge-endpoint). |
| `/Instances/{instanceId}/migrate` | POST | `{"TargetProcessDefinitionId":"order:2:…", "Mappings":[{"SourceActivityId":"review","TargetActivityId":"approve"}], "UpdateEventTriggers":false, "DryRun":false, "RequestId":"…"}` — moves one running instance to another version of its process. See [Instance migration endpoints](#instance-migration-endpoints). |
| `/Instances/migrate` | POST | `{"SourceProcessDefinitionId":"order:1:…"` *or* `"InstanceIds":["guid"]`, `"TargetProcessDefinitionId":"order:2:…", …, "ContinuationToken":null}` — moves running instances in batches. |
| `/Definitions/{key}/versions/{from}/migration-preview` | GET | `?to=2` *(optional; default: latest)* — each element of version `from` and its same-id match in `to`, the target's elements and the running-instance count. |
| `/UserTasks` | GET | *(query string)* — Paginated list of pending user tasks. See [User Task endpoints](#user-task-endpoints). |
| `/UserTasks/{activityInstanceId}` | GET | *(none)* — Single user-task lookup. |
| `/UserTasks/{activityInstanceId}/claim` | POST | `{"UserId":"alice"}` |
| `/UserTasks/{activityInstanceId}/unclaim` | POST | *(empty body)* |
| `/UserTasks/{activityInstanceId}/complete` | POST | `{"UserId":"alice", "Variables":{"approved":true}}` |
| `/UserTasks/{activityInstanceId}/fail` | POST | `{"errorMessage":"reason", "errorCode":"400"}` — fails the task; routes via Error Boundary Event if one matches. |
| `/UserTasks/{activityInstanceId}/cancel` | POST | `{"reason":"optional"}` — cancels the task; no error propagation. Idempotent. |
| `/Deployments/requests` | POST | `{"BpmnXml":"...", "Comment":"...", "DeployDisabled":false, "RequestedBy":"alice"}` — a deploy that needs approvals. See [Deployment request endpoints](#deployment-request-endpoints). |
| `/Deployments/requests` | GET | `?status=Pending&limit=100` *(both optional; `limit` at most 500)* — a bare JSON array, not the paginated envelope; newest first, without the BPMN. |
| `/Deployments/requests/{id}` | GET | *(none)* — one request. `…/{id}/bpmn` returns its BPMN XML. |
| `/Deployments/requests/{id}/approve` | POST | `{"UserId":"bob", "Comment":"optional", "UserGroups":["release-managers"]}` — `UserGroups` only when auth is off |
| `/Deployments/requests/{id}/reject` | POST | `{"UserId":"bob", "Reason":"required", "UserGroups":["release-managers"]}` |
| `/Definitions/latest` | GET | `?keys=order-process&keys=invoice` *(up to 100)* — each process's latest version with `bpmnSha256`, a SHA-256 of its BPMN XML. Used by other environments' [environments board](/fleans/guides/deployments/#environments-board). |
| `/Deployments/requests/{id}/withdraw` | POST | `{"UserId":"alice"}` — requester only. |
| `/Deployments/requests/{id}/retry` | POST | *(empty body)* — deploys an approved request whose deploy failed. |

## Endpoint details

<figure class="arch-diagram" style="--arch-ratio: 1300 / 570">
  <iframe data-arch-src="/fleans/diagrams/api-surface.html" src="/fleans/diagrams/api-surface.html?embed=1" title="REST API surface" loading="lazy"></iframe>
  <figcaption>Every request passes the opt-in JWT and rate-limit layers, then an endpoint group hands it to a process-definition, correlation or WorkflowInstance grain, or to the read-side projection. <a href="/fleans/diagrams/api-surface.html" target="_blank" rel="noopener">Open interactive diagram ↗</a></figcaption>
</figure>

### Date-time values in `Variables`

Every endpoint that takes `Variables` stores a string in ISO 8601 date-time form as a date, including inside nested objects and lists. Its original text and UTC offset are not kept: `"2026-01-01T10:00:00+05:00"` is stored as the instant `2026-01-01T05:00:00Z`. The variable is not a string afterwards, in expressions or when read back.

An instant outside the years 1–9999 in UTC, such as `"9999-12-31T23:59:59-05:00"`, is stored as the nearest end of that range.

A date without a time, such as `"2026-01-01"`, stays a string. To keep a date-time as text, send it in a form that isn't ISO 8601, such as with a prefix (`"at 2026-01-01T10:00:00+05:00"`).

Next release: a message still correlates by such a variable. `CorrelationKey` and `CorrelationKeys` values in ISO 8601 date-time form are compared as instants, so `POST /Execution/message` takes the same string that was put in `Variables`. Up to v1.0.5-beta a message never correlates by a date-time variable: use a string in another form, or a number. See [Variable resolution semantics](/fleans/guides/message-correlation/#variable-resolution-semantics).

### `POST /Definitions/deploy`

Deploys a BPMN process definition to the engine. The request body contains the raw BPMN XML as a string. On success the engine parses the XML, registers the process definition, and returns the assigned key and version number. If the same process ID is deployed again with different XML, the version is incremented automatically. Deploying exactly the XML of the latest version again creates no version: the response carries that version and `"unchanged": true`, so a CI job or a sync loop can call deploy on every run. Any change to the text, even whitespace or a comment, counts as a new version.

**Why this endpoint exists:** Before any workflow instance can be started, its process definition must be deployed. This endpoint is the programmatic entry point for uploading BPMN definitions. (The admin UI deploys through the cluster directly, not through this endpoint.)

**Request**

```json
POST /Definitions/deploy
Content-Type: application/json

{
  "BpmnXml": "<?xml version=\"1.0\" encoding=\"UTF-8\"?><definitions ...>...</definitions>"
}
```

**Success response (200)**

```json
{
  "processDefinitionKey": "my-process",
  "version": 1,
  "warnings": [],
  "unchanged": false
}
```

`unchanged` is `true` when the XML is identical to the latest version's; `version` is then that existing version, and nothing else happens (no new start-event registration, a disabled process stays disabled).

**Error response (400)** — returned when `BpmnXml` is empty, is not well-formed XML, contains a DTD (`<!DOCTYPE …>`, which BPMN does not need), is longer than 10 MB of text, or is not a deployable BPMN model (e.g. no `<process>` element). The message carries the parser diagnostic:

```json
{
  "error": "Invalid BPMN: BPMN file must contain a process element"
}
```

The same `400` rejects a definition with a condition or script that does not compile — sequence-flow conditions, complex-gateway activation and multi-instance completion conditions, conditional events and script tasks are all compiled at deploy. The message names each element and carries the parser diagnostic, and no version is stored:

```json
{
  "error": "Invalid BPMN: Process 'order-process' has invalid expressions: script task 'Task_total': ')' or operator expected (at index 18)."
}
```

**Best-practice example**

```bash
# Deploy a local BPMN file via curl
BPMN_XML=$(cat my-workflow.bpmn | jq -Rs .)
curl -s -X POST http://localhost:8081/Definitions/deploy \
  -H "Content-Type: application/json" \
  -d "{\"BpmnXml\": $BPMN_XML}"
```

This reads the `.bpmn` file, JSON-escapes it with `jq -Rs`, and sends it to the deploy endpoint. The response's `processDefinitionKey` is the `WorkflowId` you pass to `/Execution/start` to create instances.

**Custom-task inputs** — the same `400` rejects a custom task whose inputs don't fit [its plugin's parameters](/fleans/concepts/custom-tasks/#the-input-contract), naming each one. When the check can't run, for example because no worker of the task's type is connected, the deploy succeeds and the response's `warnings` array says so. It is empty otherwise.

**Conflict (409)** — returned when the cluster requires deploy approvals (`Fleans__Deployments__RequiredApprovals` above `0`). Submit a [deployment request](#deployment-request-endpoints) instead. The body carries `"code": "approvals-required"`, so a client can tell this case from any other `409`:

```json
{ "error": "This cluster requires 2 approval(s) per deployment. Submit a deployment request instead (…)", "code": "approvals-required" }
```

### Disabling and enabling a process

`POST /Definitions/disable` and `POST /Definitions/enable` take the process key (the BPMN `<process id>`) and act on its latest version:

```json
POST /Definitions/disable
Content-Type: application/json

{ "ProcessDefinitionKey": "my-process" }
```

**Success response (200)** — the latest version's summary; calling it again when the process is already disabled (or enabled) changes nothing and returns the same:

```json
{
  "processDefinitionId": "my-process:3:…",
  "processDefinitionKey": "my-process",
  "version": 3,
  "deployedAt": "2026-10-23T12:00:00+00:00",
  "activitiesCount": 4,
  "sequenceFlowsCount": 3,
  "isActive": false,
  "warnings": null,
  "unchanged": false
}
```

**Error responses**

- **400** — `{"error": "ProcessDefinitionKey is required"}`
- **404** — the key was never deployed (ProblemDetails, `detail`: `Workflow with id 'my-process' is not registered. …`)

Disabling stops new instances, whatever would start them:

- `POST /Execution/start` returns **409**. The admin UI's start of a specific version is refused the same way.
- Message, signal and conditional start events start nothing for that process. The other processes listening for the same message or signal still start.
- A timer start event's scheduler is deactivated. If its reminder fires anyway, it starts nothing.
- A call activity that calls the disabled process fails, like any other child-start failure. An error boundary on the call activity catches it.

Instances that are already running keep running. `POST /Definitions/enable` re-registers the start events.

Every silo and API host keeps its own list of which processes a message, signal or conditional start event starts. A deploy, enable or disable updates every host's list before the call returns, so the next message or signal sent to any host sees the change. A host that could not be reached at that moment catches up within 30 seconds. Disable takes effect at once in every case: each start checks that the process is enabled.

### Deployment request endpoints

A deployment request is a deploy that waits for `Fleans__Deployments__RequiredApprovals` approvals from distinct users other than the requester, then deploys itself as the next version. With `0` required, `POST /Deployments/requests` deploys at once — that is how another environment's Admin UI [promotes](/fleans/guides/deployments/#environments-and-promotion) a version here. See the [Deploy approvals guide](/fleans/guides/deployments/) for the workflow.

**Identity.** `RequestedBy` / `UserId` follow the user-task rule: required when authentication is off; under JWT auth the user comes from the token, and a body value that differs from it is rejected with `403`. `UserGroups` follows the `candidateGroups` rule: read from the body when authentication is off, from the token's `Authentication:GroupsClaim` under JWT (body ignored). They are checked against the request's `reviewerGroups` (`Fleans__Deployments__ReviewerGroups`).

**Submit**

```json
POST /Deployments/requests
Content-Type: application/json

{
  "BpmnXml": "<?xml version=\"1.0\"?><definitions ...>...</definitions>",
  "Comment": "Adds an escalation timer to the review task",
  "DeployDisabled": false,
  "RequestedBy": "alice"
}
```

**Response (201)** — the request, also returned by every action below:

```json
{
  "id": "3f0c…",
  "processDefinitionKey": "order-process",
  "requestedBy": "alice",
  "requestedAt": "2026-10-23T12:00:00+00:00",
  "comment": "Adds an escalation timer to the review task",
  "requiredApprovals": 2,
  "approvals": [],
  "status": "Pending",
  "deployDisabled": false,
  "closedBy": null,
  "closeReason": null,
  "deployedVersion": null,
  "deployError": null,
  "reviewerGroups": ["release-managers"],
  "warnings": null
}
```

`warnings` lists what the submit or deploy behind this response warned about, such as custom-task inputs it could not check.

**Response (200)** — instead of `201`, when a `Pending` request already holds exactly the same `BpmnXml` and `DeployDisabled`: that request is returned and no new one is created, so submitting the same commit twice leaves one request for reviewers. An `Approved` request whose deploy failed does not count: submitting again creates a new request that tries the deploy again. A request whose XML is already the latest deployed version still goes through review; when it deploys, the deploy reports that version unchanged.

`status` is `Pending`, `Approved` (approved; the deploy failed and `deployError` says why — `POST …/retry`), `Deployed` (`deployedVersion` set), `Rejected` or `Withdrawn`.

| Status | When |
|---|---|
| `400` | Empty or invalid BPMN, missing `UserId` (auth off), reject without `Reason`. |
| `403` | Body `UserId` differs from the token user. |
| `404` | Unknown request id. |
| `409` | The transition isn't allowed: the requester approving or rejecting their own request, a second approval by the same user, a reviewer outside `reviewerGroups`, or acting on a request that is no longer pending. |

### `POST /Execution/start`

Starts a new workflow instance from a deployed process definition. Returns the instance ID which can be used to track state, send messages, or complete activities.

**Request**

```json
POST /Execution/start
Content-Type: application/json

{
  "WorkflowId": "my-process",
  "Variables": { "amount": 100 },
  "BusinessId": "order-123"
}
```

`Variables` is optional. When provided, variables are merged into the root scope before the workflow starts.

`BusinessId` is optional. It is a business identifier for the instance, such as an order number or a contract id. See [Business id](#business-id).

`WorkflowId` is the process key and starts its latest version. To start one particular version, send `ProcessDefinitionId` instead; send exactly one of the two. See [Starting a specific version](#starting-a-specific-version).

**Success response (200)**

```json
{
  "workflowInstanceId": "3fa85f64-5717-4562-b3fc-2c963f66afa6"
}
```

**Error responses**

- **400** — `{"error": "WorkflowId or ProcessDefinitionId is required"}`, `{"error": "Send either WorkflowId or ProcessDefinitionId, not both"}`, or an invalid `BusinessId` (ProblemDetails; empty or whitespace, leading or trailing whitespace, control characters such as CR/LF or tab, or longer than 256 characters)
- **404** — the process key was never deployed (ProblemDetails, `detail`: `Workflow with id 'my-process' is not registered. …`)
- **409** — the process key is disabled (ProblemDetails, `detail`: `Process 'my-process' is disabled. Enable it before creating new instances.`)

#### Starting a specific version

Since v1.0.4-beta.

`WorkflowId` always starts the latest version. If a new version is deployed between the moment a client looks the process up and the moment it starts it, the client gets the new version. A client that records which version it started, or keeps starting an older version while a new one is being checked, can pin the version with `ProcessDefinitionId`, as Camunda 7 clients do with `POST /process-definition/{id}/start`:

1. Look up the version's id: `GET /Definitions?filters=ProcessDefinitionKey==my-process&sorts=-Version&pageSize=1` returns the latest version, with its `processDefinitionId`.
2. Store that id with your own record, such as the order.
3. Start it with that id:

```json
POST /Execution/start
Content-Type: application/json

{
  "ProcessDefinitionId": "my-process:3:20261214T093000.0000000Z",
  "Variables": { "amount": 100 },
  "BusinessId": "order-123"
}
```

Pinning the version does not make the start safe to repeat: every `POST /Execution/start` creates a new instance, so sending the same request again after a lost response or a `202` starts a second one. Look for the instance first: by the id a `202` returned, or by your business id (`GET /Definitions/my-process/instances?businessId=order-123`). That list runs slightly behind, so an empty answer right after a failed request does not prove that nothing started. When a start must happen once, use a message start event and send the message with an [`IdempotencyKey`](#retrying-a-message); it starts the latest version, not a pinned one.

The instance runs that version even when a newer one has been deployed since. Its `processDefinitionId` on `GET /Instances/{id}/state` and `GET /Definitions/{key}/instances` is the one you sent. The responses and the timeout are the same as for a start by key, and so is the permission (`operator` role; Next release: or `starter`):

| Case | Response |
|---|---|
| Started | `200 {"workflowInstanceId":"…"}` |
| The start outlasted the 30 s call timeout | `202 {"workflowInstanceId":"…"}` — look the instance up by that id instead of retrying |
| `ProcessDefinitionId` is not in the form `{key}:{version}:{timestamp}` | `400` ProblemDetails, `detail`: `Invalid ProcessDefinitionId format: '…'` |
| No such version is deployed | `404` ProblemDetails, `detail`: `Process definition with id '…' is not registered.` (a start by an unknown key says `Workflow with id '…' is not registered.`) |
| The process is disabled | `409` ProblemDetails, the same as a start by key. Disabling applies to the whole key, so no version of it starts |

#### Business id

A process instance can have a business id: a value your systems already know, such as an order number. Use it to find "the process for order 123" without storing the generated instance GUID. It follows Camunda 8.9+'s [`businessId`](https://docs.camunda.io/docs/next/components/concepts/process-instance-creation/):

- **Set only at start**, on `POST /Execution/start`, on `POST /Execution/message` when a message start event creates the instance, or in the admin UI's **Business ID for Start** field. It can't be changed afterwards: a message correlated to a running instance does not change it. A message that names a business id reaches only an instance with it ([Scoping a message](#scoping-a-message-to-a-business-id)). Instances started by timers, signals, conditional starts or call activities have none.
- **At most 256 characters**, and not empty or whitespace. An invalid value returns **400**.
- **Stored exactly as sent.** Leading or trailing whitespace is rejected with `400` rather than trimmed, so the value you look up is the value you started with.
- **Not unique.** Two instances can share a business id. Fleans does not enforce uniqueness, so filter by it and pick the instance you need.
- **Not inherited.** A call activity's child instance does not get the parent's business id.
- **Visible everywhere:** as `businessId` on `GET /Instances/{id}/state` and on the instance listings. Find instances by it with the `businessId` query parameter, for example `/Definitions/my-process/instances?businessId=order-123`. It matches exactly, so values with `,` or `|` work too (URL-encode them); those characters would split a Sieve `filters` term. A padded, too-long or control-character value returns `400`; an empty value is ignored (no filter). The MCP `ListInstances` tool takes the same `businessId` argument. It also appears in the admin UI, and external-task handlers (including custom-task plugins) get it as `ExternalTaskContext.BusinessId`.

### `POST /Execution/message`

Delivers a message to workflow instances waiting for it, correlated by key. Used to trigger intermediate message catch events and message start events.

**Request**

```json
POST /Execution/message
Content-Type: application/json

{
  "MessageName": "payment-received",
  "CorrelationKey": "order-123",
  "Variables": { "paymentId": "pay-456" }
}
```

**Success response (200)**

```json
{
  "delivered": true,
  "workflowInstanceIds": ["3fa85f64-5717-4562-b3fc-2c963f66afa6"],
  "correlated": true
}
```

- **`correlated: true`** — the message was delivered to a waiting instance, and `workflowInstanceIds` holds that one instance: the instance whose catch event, boundary event or event sub-process received it. For a catch in a process started by a call activity, that is the child instance, not the root. Since v1.0.5-beta.
- **`correlated: false`** — no instance was waiting, and `workflowInstanceIds` lists the instances that message start events created.

**Error responses**

- **400** — `{"error": "MessageName is required"}`, or an invalid `BusinessId` (ProblemDetails)
- **400** — `CorrelationKeys` together with `CorrelationKey`, empty, with a blank name or value, containing `businessId`, or with one entry and no `BusinessId` (ProblemDetails)
- **400** — a blank `IdempotencyKey`, or one that makes `MessageName` + `/` + the URL-escaped key longer than 1024 characters (ProblemDetails)
- **404** — `{"error": "No subscription or start event found for message 'payment-received'"}` — no workflow instance is waiting for this message and correlation key, and no enabled process has a message start event for it
- **409** — a delivery to the instance waiting on this message and correlation key is still running (ProblemDetails, `detail`: `Concurrent delivery: …`). It takes well under a second: send the request again, with the same `IdempotencyKey` if it has one. A `BusinessId` that matches neither the waiting instance nor one that started waiting during that delivery gets the same answer as no subscription, never this `409`

#### Scoping a message to a business id

Since v1.0.4-beta.

With `BusinessId` set, the message is delivered only to an instance with that business id. One with another business id, or none, is treated exactly like no subscription: the request goes on to message start events, so one that matches starts a new instance (`200`), and without one the answer is `404`. A message keyed by several values (`correlationKey="= businessId, signActionId"` in the BPMN) takes the variables in `CorrelationKeys` and the business id in `BusinessId`:

```json
POST /Execution/message
Content-Type: application/json

{
  "MessageName": "otpConfirmed",
  "BusinessId": "order-123",
  "CorrelationKeys": { "signActionId": "sign-1" }
}
```

`CorrelationKeys` holds one entry per name the BPMN lists, in any order, except `businessId`. A single entry needs `BusinessId`; for a one-variable key send `CorrelationKey`. See [Correlating by several values](/fleans/guides/message-correlation/#correlating-by-several-values).

#### Retrying a message

Without an `IdempotencyKey`, a retried request is a second message: if the first one started instances through a message start event and only its response was lost, the retry starts them again. Send an `IdempotencyKey` — a value unique to this message, such as an event id or a request id — and the request can be retried safely:

```json
POST /Execution/message
Content-Type: application/json

{
  "MessageName": "order-placed",
  "Variables": { "orderId": "order-123" },
  "IdempotencyKey": "evt-8f14e45f"
}
```

- **A repeat does nothing and returns the first outcome.** A request with the same `MessageName` and `IdempotencyKey` within **24 hours** of the first returns its response: the same `workflowInstanceIds` and `correlated` value: the started instances, or the waiting instance that received it. It does not start, correlate or merge variables again. The first request wins: a repeat with other `Variables`, `CorrelationKey` or `BusinessId` still gets the first outcome.
- **Concurrent repeats are safe.** Requests with one key run one at a time; the others wait and get the first outcome.
- **An interrupted request resumes.** The instance ids are recorded before the first instance starts, so a retry after a crash or timeout starts the same instances, not new ones.
- **A delivery that failed late is not applied twice.** If the first request reached a waiting instance and applied the message but failed before answering (a timeout, say), the repeat is recognised by the instance and answers `"delivered": true` with that instance's id, without applying it again. A non-interrupting message boundary event or event sub-process fires once for the message and keeps waiting for the next one. This holds while fewer than 10 other messages have reached the same listener since; a repeat after that is applied again. Without a key, a retried request is a new message and fires it again.
- **A request that delivered nothing is not recorded** (404, or every subscribed process disabled): a retry is tried again, for example after you deploy or enable the process.
- **The key is scoped to the message name.** The same `IdempotencyKey` on another message name is another message.
- **Only requests with a key pay for it**: one extra grain call and one or two writes to the `MessageDeduplications` table. After 24 hours the key starts afresh. Expired rows are not deleted yet.
- **Signals are not deduplicated.** A signal is a broadcast with no identity, so `POST /Execution/signal` takes no `IdempotencyKey`. When a start must happen once, use a message start event with a key.

### `POST /Execution/signal`

Broadcasts a signal to all workflow instances listening for it. Unlike messages, signals have no correlation key — every matching listener receives the signal.

**Request**

```json
POST /Execution/signal
Content-Type: application/json

{
  "SignalName": "global-alert"
}
```

**Success response (200)**

```json
{
  "deliveredCount": 2,
  "workflowInstanceIds": [
    "3fa85f64-5717-4562-b3fc-2c963f66afa6"
  ]
}
```

`workflowInstanceIds` lists only the instances this signal **started** through a signal start event, and is `null` when there are none. Here two waiting instances get the signal and one new instance was started.

**Error responses**

- **400** — `{"error": "SignalName is required"}`
- **404** — `{"error": "No subscription or start event found for signal 'global-alert'"}` — no workflow instance is listening for this signal and no enabled process has a signal start event for it

`deliveredCount` counts the waiting instances the signal was queued for. The call returns once the deliveries are queued; the instances receive the signal moments later, at the pace set by `Fleans:Signals:DeliveryConcurrency` (see [Configuration](/fleans/reference/configuration/#signals)).

### `POST /Execution/complete-activity`

Completes a manual activity (e.g., a task waiting for external input) on a running workflow instance, optionally passing output variables.

**Request**

```json
POST /Execution/complete-activity
Content-Type: application/json

{
  "WorkflowInstanceId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
  "ActivityId": "review-task",
  "Variables": { "approved": true }
}
```

**Success response (200)** — empty body

**Error responses**

- **400** — `{"error": "WorkflowInstanceId is required"}` / `{"error": "ActivityId is required"}`
- **404** — no workflow instance with that id (ProblemDetails, `detail`: `Workflow instance '<id>' not found.`)
- **409** — the activity has no active entry: unknown activity id, or an activity that already completed (ProblemDetails, `detail`: `No active entry found for activity 'review-task'.`). Also returned when the activity is a user task — use the `/UserTasks/{id}/complete` endpoint instead.
- **503** — the instance is briefly unavailable after its journal write conflicted with another writer (ProblemDetails; log 1137). Nothing of the call was applied: retry it.

With `ActivityInstanceId` — for example the `activity_instance_id` of a task an [external worker](/fleans/guides/external-workers/) received — the call completes exactly that activity instance and answers **200** without doing anything when it has already completed, failed or been cancelled. A worker that got the same task twice, or retries after a timeout, can therefore send the completion again. Without it, the active instance of `ActivityId` completes and a repeat is a **409**.

### `POST /Execution/fail-activity`

Fails one activity instance with a BPMN error, for external workers whose work failed. `ErrorCode` is matched by error boundary events and error event sub-processes; with no match the instance fails. `Variables` (optional) are merged into the scope of whatever catches the error. Like a completion with `ActivityInstanceId`, a failure of an activity instance that has already finished is ignored.

```json
POST /Execution/fail-activity
Content-Type: application/json

{
  "WorkflowInstanceId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
  "ActivityId": "charge-payment",
  "ActivityInstanceId": "9b2c4e1a-6f3d-4b8e-a1c2-7d5e9f0a1b2c",
  "ErrorCode": "PAYMENT_DECLINED",
  "ErrorMessage": "card declined",
  "Variables": { "declineReason": "insufficient-funds" }
}
```

**Success response (200)** — empty body

**Error responses**

- **400** — `WorkflowInstanceId`, `ActivityId`, `ActivityInstanceId` or `ErrorCode` missing
- **404** — no workflow instance with that id

### Read endpoints

Paginated read endpoints accept `page` (default 1), `pageSize` (default 20, max 100), and Sieve `sorts` / `filters` query parameters, and return `{"items": [...], "totalCount": n, "page": p, "pageSize": s, "isTotalCountCapped": false}`. An unknown key or version returns an empty page (200), not 404. The instance lists stop counting past 10,000 matches or the end of the requested page, whichever is further: then `isTotalCountCapped` is `true` and `totalCount` is one more than that limit, meaning "at least this many". Keep requesting the next page while it returns items; the count grows with the page. Instance lists with no `sorts` return newest first. Other lists always return an exact count. `isTotalCountCapped` since v1.0.5-beta. A `sorts` or `filters` field an endpoint doesn't list is **ignored, not rejected**: the answer is `200` with the unfiltered list, so check the spelling.

| Verb | Path | Returns |
| --- | --- | --- |
| GET | `/Definitions` | Deployed process-definition versions (`processDefinitionId`, `processDefinitionKey`, `version`, `deployedAt`, `activitiesCount`, `sequenceFlowsCount`, `isActive`; `warnings` and `unchanged` only mean something in a deploy response). Filterable on `ProcessDefinitionKey`, `Version`, `IsActive`; sortable on `ProcessDefinitionKey`, `Version`, `DeployedAt`. |
| GET | `/Definitions/{key}/instances` | Instances of every version of `key` (`instanceId`, `processDefinitionId`, `isStarted`, `isCompleted`, `isCancelled`, timestamps). Filterable on `IsStarted`, `IsCompleted`, `IsCancelled`, `IsFailed`, `BusinessId`, `CreatedAt`; sortable on `CreatedAt`, `CompletedAt`, `ExecutionStartedAt`; `businessId=<value>` is an exact-match filter. Each row also carries `businessId` (or `null`) and `stateVersion`, the event-log version the row reflects. |
| GET | `/Definitions/{key}/{version}/instances` | Same, restricted to one version. |
| GET | `/custom-tasks` | Custom-task plugin catalog: one entry per task type with `displayName`, `parameterSchema`, the `siloNames` hosting it, `category` (or `null`), `visibility` (`Public` or `Private`) and `allowedProcessKeys` (empty for a public plugin), and `versions`, the [connected plugin versions](/fleans/concepts/custom-tasks/#catalog--liveness). A private plugin whose hosts are gone is listed with no `siloNames`. Not paginated. |
| GET | `/custom-tasks/{taskType}` | One catalog entry; **404** if no plugin registers that task type. |
| PUT | `/custom-tasks/{taskType}/allowed-processes` | Replaces a [private plugin's allow-list](/fleans/concepts/custom-tasks/#categories-and-private-plugins) with the body `{ "processKeys": ["billing"] }` and returns the entry. **400** on a blank key, **404** if no plugin registers that task type, **409** if the plugin is public. Later deployments are checked against the new list; running instances are not affected. |

```bash
curl 'http://localhost:8081/Definitions?sorts=-Version&filters=ProcessDefinitionKey==my-process'
curl 'http://localhost:8081/Definitions/my-process/2/instances?filters=IsCompleted==true'
curl 'http://localhost:8081/custom-tasks/rest-call'   # 404 unless a host runs the REST Caller plugin
```

### User Task endpoints

<!-- DRIFT-GUARD: route + body shapes verified against the [UserTasksController](https://github.com/nightBaker/fleans/blob/main/src/Fleans/Fleans.Api/Controllers/UserTasksController.cs) (controller split landed in PR #614 / issue #587). Re-verify when controller changes. -->

User-task endpoints expose the human-in-the-loop lifecycle of `<bpmn:userTask>` activities. The conceptual model (states, who-can-claim, expected outputs) lives in the [User Tasks guide](/fleans/guides/user-tasks/) — this section is the authoritative wire reference.

**User Task operations summary**

| Verb | Path | Surface | Body | Role and caller check (auth on) | Success |
| --- | --- | --- | --- | --- | --- |
| GET  | `/UserTasks`                            | Query    | — | `user`; a caller without `operator` sees only the tasks it may claim or has claimed | `200 OK` |
| GET  | `/UserTasks/{activityInstanceId}`       | Query    | — | `user`; a task the caller may not see answers `404` | `200 OK` |
| POST | `/UserTasks/{activityInstanceId}/claim`    | Mutation | `UserId`, `UserGroups` (no auth only) | `user` + [who can claim](/fleans/guides/user-tasks/#who-can-claim) | `200 OK` |
| POST | `/UserTasks/{activityInstanceId}/unclaim`  | Mutation | — | `user`; the user holding the claim, or `operator` | `200 OK` |
| POST | `/UserTasks/{activityInstanceId}/complete` | Mutation | `UserId` (no auth only), `Variables` | `user`; the user holding the claim | `200 OK` |
| POST | `/UserTasks/{activityInstanceId}/fail`     | Mutation | `ErrorMessage` (required), `ErrorCode` | `user`; the user holding the claim, or `operator` | `200 OK` |
| POST | `/UserTasks/{activityInstanceId}/cancel`   | Mutation | `Reason` (optional) | `operator` | `200 OK` |

The role column applies with API-level JWT bearer auth, which is opt-in for the entire API — see [Authentication](/fleans/reference/authentication/#turn-on-sign-in) and [Authorization (roles)](/fleans/reference/authorization/). With auth disabled every role check allows everyone, and the `UserId` field in claim/complete bodies is trusted as the acting user. With JWT auth enabled, the acting user comes from the token's `Authentication:UserIdClaim` claim. The body `UserId` is then optional, and a value that differs from the token is rejected with `403`.

#### Error response shapes

The User Task endpoints emit two distinct error wire shapes depending on which layer rejects the request:

| Status | Surface | Wire shape |
| --- | --- | --- |
| `400` (model-binding) | ASP.NET auto via `[ApiController]` + `AddProblemDetails()` | `application/problem+json` (RFC 7807) |
| `400` (controller-emitted, e.g. `UserId is required`) | Custom `ErrorResponse` | `{"error":"..."}` |
| `403` (role missing) | ASP.NET authorization | empty body |
| `403` (caller check, e.g. not the claim holder, or a body `UserId` that differs from the token) | Custom `ErrorResponse` | `{"error":"..."}` |
| `404` (task not found) | Custom `ErrorResponse` | `{"error":"..."}` |
| `409` (claim rejected, or one of the `/complete` cases: task not claimed, claimed by another user, missing required outputs, undeclared outputs) | Custom `ErrorResponse` | `{"error":"..."}` (the cases differ only by message text — see the `/complete` section below) |
| `5xx` (unhandled exception) | `GlobalExceptionHandler` ProblemDetails | `application/problem+json` (RFC 7807) |

Property casing in the controller-emitted `{"error":"..."}` shape is camelCase — the Fleans API serializes via the System.Text.Json default policy.

#### `GET /UserTasks`

Lists pending user tasks across all running workflow instances, with optional filters and standard pagination/sort/filter query parameters.

With authentication on, what a caller sees depends on its role:

- `operator` and `admin` see every task and may filter freely.
- A caller with only the `user` role sees its own work. Without parameters the list holds the tasks whose `assignee` or `candidateUsers` name the caller and the tasks the caller has claimed (also those claimed through a candidate group). `assignee` may only be the caller's own id, and `candidateGroup` only one of the caller's groups (it then lists that group's tasks); anything else returns `403`. Tasks with no assignee and no candidates are not in a `user`'s list, although the caller may still claim one by id.

**Request**

```
GET /UserTasks?assignee=alice&candidateGroup=approvers&page=1&pageSize=20&sorts=&filters=
```

| Query param | Type | Description |
|---|---|---|
| `assignee` | `string?` | Restrict to tasks assigned to this user, claimed by it, or naming it as a candidate user. |
| `candidateGroup` | `string?` | Restrict to tasks where this group is a candidate. |
| `page` | `int` (default `1`) | 1-based page index. |
| `pageSize` | `int` (default `20`) | Page size. |
| `sorts` | `string?` | Sieve sort expression on `CreatedAt` (`CreatedAt`, `-CreatedAt`). |
| `filters` | `string?` | Sieve filter expression on `TaskState` or `CreatedAt`. |

**Success response (200)** — the paginated envelope, with the tasks in `items`:

```json
{
  "items": [
    {
      "workflowInstanceId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
      "activityInstanceId": "8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8",
      "activityId": "review-task",
      "assignee": "alice",
      "candidateGroups": ["approvers"],
      "candidateUsers": [],
      "claimedBy": null,
      "taskState": "Created",
      "createdAt": "2026-05-03T10:30:00+00:00",
      "expectedOutputVariables": ["approved"],
      "processDefinitionKey": "order-process"
    }
  ],
  "totalCount": 1,
  "page": 1,
  "pageSize": 20,
  "isTotalCountCapped": false
}
```

**Curl example**

```bash
curl "http://localhost:8081/UserTasks?assignee=alice&page=1&pageSize=20"
```

#### `GET /UserTasks/{activityInstanceId}`

Returns a single user task by its activity-instance id, or `404` if the id is unknown / no longer pending. With authentication on, a caller with only the `user` role also gets `404` for a task that is neither claimable by it (assignee, candidate user, candidate group, or no constraint at all) nor claimed by it.

**Request**

```
GET /UserTasks/8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8
```

**Success response (200)** — single `UserTaskResponse` (same shape as the array element above).

**Error response (404)**

```json
{ "error": "User task '8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8' not found" }
```

**Curl example**

```bash
curl http://localhost:8081/UserTasks/8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8
```

#### `POST /UserTasks/{activityInstanceId}/claim`

Claims a pending task for `UserId`. The first claim wins: claiming a task that is already claimed is a `409`, also for the user who holds it, until it is unclaimed (see the [User Tasks guide](/fleans/guides/user-tasks/) for the lifecycle table).

**Request**

```json
POST /UserTasks/8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8/claim
Content-Type: application/json

{ "UserId": "alice" }
```

| Body field | Type | Required | Description |
|---|---|---|---|
| `UserId` | `string` | yes without auth; optional under JWT | Acting user. Under JWT the token's user is used, and a differing value returns `403`. |
| `UserGroups` | `string[]` | no | The acting user's groups, checked against the task's `candidateGroups`. Read from the body only without auth; under JWT the groups come from the token's `Authentication:GroupsClaim` and this field is ignored. |


**Success response (200)** — empty body.

**Error responses**

- **400** — `{"error": "UserId is required"}` — auth disabled and the body is missing or `UserId` is empty/whitespace.
- **403** — JWT auth only: `{"error": "UserId does not match the authenticated user"}` when the body `UserId` differs from the token, or `{"error": "Authenticated user has no user id claim"}` when the token lacks the configured claim.
- **404** — `{"error": "User task '<id>' not found"}` — no pending task with that activity-instance id.
- **409** — claim rejected by the domain layer (the caller is not in `Assignee` / `CandidateUsers` / `CandidateGroups`, or the task is already claimed); the body is the underlying `InvalidOperationException` message.

**Curl example**

```bash
curl -X POST http://localhost:8081/UserTasks/8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8/claim \
  -H "Content-Type: application/json" \
  -d '{"UserId":"alice"}'
```

#### `POST /UserTasks/{activityInstanceId}/unclaim`

Releases an existing claim so another user can claim the task. The body is empty.

:::note[Who may unclaim]
With authentication on, only the user holding the claim, an `operator` or an `admin` may release it; anyone else gets `403` (`{"error": "Only the user holding the claim or an operator can release this task"}`). With authentication off there are no identities to check and any caller can unclaim.
:::

**Request**

```
POST /UserTasks/8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8/unclaim
Content-Type: application/json
```

**Success response (200)** — empty body. A task nobody has claimed answers `409` (`"Task must be in Claimed state to unclaim"`).

**Error response (404)**

```json
{ "error": "User task '8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8' not found" }
```

**Curl example**

```bash
curl -X POST http://localhost:8081/UserTasks/8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8/unclaim \
  -H "Content-Type: application/json"
```

#### `POST /UserTasks/{activityInstanceId}/complete`

Completes the task on behalf of `UserId`, merging `Variables` into the enclosing scope and advancing the token. The caller **must** be the current claimer, and **all** variables declared in `<fleans:expectedOutputs>` must be present.

**Request**

```json
POST /UserTasks/8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8/complete
Content-Type: application/json

{
  "UserId": "alice",
  "Variables": { "approved": true, "reviewerComment": "looks good" }
}
```

| Body field | Type | Required | Description |
|---|---|---|---|
| `UserId` | `string` | yes without auth; optional under JWT | Acting user — must match `claimedBy` on the task. Under JWT the token's user is used, and a differing value returns `403`. |
| `Variables` | `object?` | optional unless the task declares `expectedOutputVariables` | Output variables merged into the workflow's enclosing scope. When the task declares `expectedOutputVariables`, every entry must have a value here and no other variable is accepted. |

**Success response (200)** — empty body. The task is removed from the registry; subsequent `GET /UserTasks/{id}` returns `404`.

**Error responses**

- **400** — `{"error": "UserId is required"}` — auth disabled and no `UserId` in the body.
- **403** — JWT auth only: the body `UserId` differs from the token, or the token lacks the configured user-id claim (same bodies as `claim`).
- **404** — `{"error": "User task '<id>' not found"}` — already completed, never existed, or wrong id.
- **409 — wrong claimer**:

  ```json
  { "error": "Task is claimed by another user" }
  ```

  The message does not name the user holding the claim. A task nobody has claimed yet answers `{ "error": "Task must be claimed before completing" }`.

- **409 — missing required outputs**:

  ```json
  { "error": "Missing required output variables: approved, reviewerComment" }
  ```

  Distinguishable by the `Missing required output variables:` prefix. The list is the comma-joined set of declared `<fleans:expectedOutputs>` entries that are absent from the supplied `Variables`.

- **409 — undeclared outputs**:

  ```json
  { "error": "Variables not declared as task outputs: amount" }
  ```

  The task declares `<fleans:expectedOutputs>` and `Variables` holds a name that is not among them. The declared outputs are the whole contract, so a form cannot overwrite other process variables. A task without declared outputs accepts any variables.

**Curl example**

```bash
curl -X POST http://localhost:8081/UserTasks/8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8/complete \
  -H "Content-Type: application/json" \
  -d '{"UserId":"alice","Variables":{"approved":true}}'
```

#### `POST /UserTasks/{activityInstanceId}/fail`

Fails a pending user task with an error code and message. The engine routes the failure through the standard `FailActivity` path — if an Error Boundary Event is attached to the task and its error code matches, the workflow continues via that boundary; otherwise the workflow instance enters a top-level error state.

Both operations are **idempotent**: calling them on a task that is already in a terminal state (`Completed`, `Failed`, or `Cancelled`) returns `200 OK` without re-emitting events.

With authentication on, `/fail` is for the user holding the claim, an `operator` or an `admin` (`403` otherwise), and `/cancel` needs `operator` or `admin`.

**Request body**

```json
{
  "errorMessage": "User rejected the task",
  "errorCode": "400"
}
```

| Field | Type | Required | Description |
|---|---|---|---|
| `errorMessage` | `string` | **Yes** | Human-readable failure reason. |
| `errorCode` | `string` | No (default `"500"`) | Error code matched against Error Boundary Events. |

**Response codes**

- **200** — task failed (or was already terminal — idempotent).
- **400** — `{"error": "ErrorMessage is required"}`.
- **404** — `{"error": "User task '<id>' not found"}` — task never existed.

**Curl example**

```bash
curl -X POST http://localhost:8081/UserTasks/8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8/fail \
  -H "Content-Type: application/json" \
  -d '{"errorMessage":"User rejected the task","errorCode":"400"}'
```

#### `POST /UserTasks/{activityInstanceId}/cancel`

Cancels a pending user task. The activity is marked terminal with `ActivityCancelled` and removed from the task list. No error propagation occurs — the workflow branch simply stops at the cancelled task. The request body is optional.

**Request body (optional)**

```json
{ "reason": "Operator cancelled" }
```

| Field | Type | Required | Description |
|---|---|---|---|
| `reason` | `string?` | No | Free-text cancellation reason stored in logs. |

**Response codes**

- **200** — task cancelled (or was already terminal — idempotent).
- **404** — `{"error": "User task '<id>' not found"}` — task never existed.

**Curl example**

```bash
curl -X POST http://localhost:8081/UserTasks/8b2e1a7c-9d3f-4e5b-a1c2-d3e4f5a6b7c8/cancel \
  -H "Content-Type: application/json" \
  -d '{"reason":"Operator cancelled"}'
```

#### See also

- [User Tasks guide](/fleans/guides/user-tasks/) — conceptual model, state diagram, BPMN authoring (`<fleans:expectedOutputs>`).
- [Authentication](/fleans/reference/authentication/) — opt-in JWT bearer auth that gates every API endpoint, including the User Task surface.

### Instance State endpoint

`GET /Instances/{instanceId}/state` returns a per-instance state snapshot including `activeActivityIds`, `completedActivityIds`, `isStarted`, `isCompleted`, `isCancelled`, `isFailed`, `businessId`, `stateVersion`, `isFromReadModel`, and related fields.

`stateVersion` is the event-log version the snapshot reflects, and `isFromReadModel` says where it came from: `false` — the instance's grain, its exact current state; `true` — the read model, as of that version.

`isCompleted` means *terminal*. Tell the outcomes apart with the two flags: `isCancelled: true` → cancelled, `isFailed: true` → an unhandled activity failure ended the instance (see [Unhandled errors fail the instance](/fleans/guides/error-handling/#unhandled-errors-fail-the-instance)); both `false` → completed successfully. The failing activity is listed in `completedActivities` with a non-null `errorState`.

This endpoint is intended for **diagnostics and load-test polling**, not for high-frequency production use. A running instance is answered by its grain (live state; an idle instance is activated for it). A finished one is answered from the read-side EF projection, which the projector writes shortly after it completes; until then the grain answers, so the response always reflects your own last call. Instance lists (`GET /Definitions/{key}/instances`) read only the projection and can lag a just-started or just-finished instance by a moment; each row's `stateVersion` is the event-log version it reflects.

```bash
curl http://localhost:8081/Instances/<guid>/state
```

Returns 404 with `{"error":"Instance {id} not found"}` if no instance with that ID was ever started.

Rate limiting: uses the `polling` policy. See [Rate Limiting](#rate-limiting) below for opt-in semantics.

### Purge endpoint

`POST /Instances/purge` deletes everything stored for workflow instances that **finished** (completed, cancelled or failed) before `CompletedBefore`: their event journal, snapshot, read-model rows and user tasks. Running instances are never touched. A child instance is kept while its parent is still running. Fleans does not run this on a schedule; call it from your own scheduled job. When and why to run it: [Retention](/fleans/reference/persistence/#retention-purging-finished-instances).

| Field | Required | Default | Notes |
|---|---|---|---|
| `CompletedBefore` | yes | — | ISO-8601 timestamp. Must be at least 1 hour in the past. |
| `BatchSize` | no | `500` | Batch size for each category, `1`–`5000`. |
| `MaxInstances` | no | `10000` | Maximum instances and, separately, message keys examined per call. |

```bash
curl -X POST http://localhost:8081/Instances/purge \
  -H 'Content-Type: application/json' \
  -d '{"CompletedBefore":"2026-07-01T00:00:00Z"}'
# {"purgedCount":10000,"hasMore":true,"purgedMessageDeduplicationsCount":500}
```

Each call deletes at most `MaxInstances` instances, oldest first. Call it again until `hasMore` is `false`. Returns `400` when `CompletedBefore` is missing or less than an hour ago, or when a size is out of range.

It also examines up to `MaxInstances` message-idempotency records in batches of `BatchSize` and
deletes those whose 24-hour window has expired, independently of `CompletedBefore`. This runs
even when there are no instances to delete. `purgedCount` counts instances only;
`purgedMessageDeduplicationsCount` counts deleted message records. `hasMore` covers both categories.

Purged data cannot be restored. Back up first if you need to keep it.

Rate limiting: uses the `admin` policy.

### Instance migration endpoints

Move running instances to another version of the same process (#1069). Guide: [Instance migration](/fleans/guides/instance-migration/).

**`GET /Definitions/{key}/versions/{from}/migration-preview?to={to}`** — the default (same-id) mapping. `to` defaults to the latest version. Returns `404` when either version is not deployed.

| Field | Meaning |
|---|---|
| `processDefinitionKey`, `sourceVersion`, `targetVersion` | The process and the two versions compared. |
| `sourceProcessDefinitionId`, `targetProcessDefinitionId` | The ids to pass to the migrate endpoints. |
| `runningInstanceCount` | Running instances of `from`, from the read model (it runs slightly behind). |
| `elements[]` | Each element of `from` (nested ones too): `sourceActivityId`, `sourceActivityType`, `targetActivityId` / `targetActivityType` (the same-id element, or `null`), `problem` (a rejection code when the same-id mapping does not work). |
| `targetElements[]` | Every element of `to` (`activityId`, `activityType`) a source element can be mapped to. |

**`POST /Instances/{instanceId}/migrate`** — one instance.

| Field | Required | Default | Notes |
|---|---|---|---|
| `TargetProcessDefinitionId` | yes | — | A version of the instance's process. |
| `Mappings` | no | `[]` | `{SourceActivityId, TargetActivityId}` pairs; other elements map to the same id. |
| `UpdateEventTriggers` | no | `false` | Re-arm timers and message/signal subscriptions whose definition changed. Off: they keep their due time and subscription. |
| `DryRun` | no | `false` | Only validate. |
| `RequestId` | no | generated | The migration id is `{RequestId}:{instanceId}`; the same request again is a no-op. |

Answers `200` with `{instanceId, outcome, sourceProcessDefinitionId, targetProcessDefinitionId, rejections:[{code, activityId, message}], error}`. `outcome` is `Migrated`, `AlreadyMigrated`, `Migratable` (dry run) or `Rejected`. A rejected (non-dry-run) migration answers `409` with the same body; `404` for an unknown instance or target version; `400` without `TargetProcessDefinitionId`.

**`POST /Instances/migrate`** — a batch. The same fields plus exactly one selector: `InstanceIds` (at most `Fleans:Migration:MaxBatchSize`, else `400`) or `SourceProcessDefinitionId` (its running instances, `MaxBatchSize` at a time; pass the response's `continuationToken` back as `ContinuationToken` for the next batch). Answers `200`:

```json
{
  "requestId": "order-v1-to-v2",
  "dryRun": false,
  "outcomes": { "Migrated": 98, "Rejected": 2 },
  "rejectionCodes": { "in-flight-work": 2 },
  "results": [ { "instanceId": "…", "outcome": "Migrated", "rejections": [] } ],
  "continuationToken": "3f2c…"
}
```

A per-instance `Failed` outcome (unknown instance, a grain call that threw) carries `error`. Rejection codes: [Instance migration guide](/fleans/guides/instance-migration/#validation-and-dry-run).

Rate limiting: `admin` for the migrate endpoints, `read` for the preview.

### Rate limiting

Every API endpoint except the two custom-task catalog reads (`GET /custom-tasks`, `GET /custom-tasks/{taskType}`) has a rate-limiting attribute (`workflow-mutation`, `task-operation`, `read`, `admin`, `polling`), but rate limiting is **opt-in**: it only activates when the `RateLimiting` configuration section is present. Each caller has its own budget per policy: with authentication on, the token's subject (`sub`), so users behind one proxy or NAT address do not share a budget; without a token, the remote address. Behind a reverse proxy an anonymous API sees only the proxy's address unless forwarded headers are enabled (`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, see [Deployment](/fleans/reference/deployment/)). Default `appsettings.json` has no such section, so the middleware is off by default. When activating rate limiting, populate **all five** policies together — partially populating the section causes unregistered-policy endpoints to return HTTP 500.

#### Configuration example

Add this to your `appsettings.json` (or `appsettings.Production.json`):

```json
{
  "RateLimiting": {
    "WorkflowMutation": { "Window": 60, "PermitLimit": 100 },
    "TaskOperation":    { "Window": 60, "PermitLimit": 100 },
    "Read":             { "Window": 60, "PermitLimit": 200 },
    "Admin":            { "Window": 60, "PermitLimit": 50  },
    "Polling":          { "Window": 1,  "PermitLimit": 1000 }
  }
}
```

- **`Window`** — time window in seconds (default: 60)
- **`PermitLimit`** — maximum requests per window per caller (default: 100)

The rate limiter uses a **fixed window** algorithm, partitioned per caller: the token's `sub` when the request is authenticated, otherwise the remote address.


#### Policy → endpoint mapping


Paths are relative to the API base URL.

| Policy | Endpoints | Description |
|--------|-----------|-------------|
| `WorkflowMutation` | `POST /Execution/start`, `/Execution/message`, `/Execution/signal`, `/Execution/evaluate-conditions`, `/Definitions/deploy`, `/Deployments/requests` | Workflow lifecycle write operations (start instance, deliver event, evaluate conditions, deploy BPMN) |
| `TaskOperation` | `POST /Execution/complete-activity`, `/Execution/fail-activity`, `GET /Execution/{workflowInstanceId}/activities/{activityInstanceId}/variables`, `POST /UserTasks/{activityInstanceId}/claim`, `/UserTasks/{activityInstanceId}/unclaim`, `/UserTasks/{activityInstanceId}/complete`, `/UserTasks/{activityInstanceId}/fail`, `/UserTasks/{activityInstanceId}/cancel` | Activity-completion + user-task operations — see [User Tasks guide](/fleans/guides/user-tasks/) |
| `Read` | `GET /Definitions`, `/Definitions/{key}/instances`, `/Definitions/{key}/{version}/instances`, `/UserTasks`, `/UserTasks/{activityInstanceId}`, `/Deployments/requests`, `/Deployments/requests/{id}`, `/Deployments/requests/{id}/bpmn`, `/Definitions/latest`, `/Definitions/{key}/versions/{from}/migration-preview` | Read-only queries |
| `Admin` | `POST /Definitions/disable`, `/Definitions/enable`, `/Instances/purge`, `/Instances/{instanceId}/migrate`, `/Instances/migrate`, `/Deployments/requests/{id}/approve`, `…/reject`, `…/withdraw`, `…/retry`, `PUT /custom-tasks/{taskType}/allowed-processes` | Admin operations on process definitions, deployment reviews, custom-task settings and instance retention |
| `Polling` | `GET /Instances/{instanceId}/state` | High-frequency state polling |

#### Environment variable overrides

For Docker Compose or container deployments, use `__` (double underscore) notation:

```bash
RateLimiting__WorkflowMutation__PermitLimit=1000
RateLimiting__WorkflowMutation__Window=1
RateLimiting__Polling__PermitLimit=10000
```

> **Important:** Either configure all five policies or leave the `RateLimiting` section absent entirely. A partial configuration will cause HTTP 500 errors on endpoints whose policy is not registered.

#### Adaptive admission limit

Independently of the fixed policies above, the `WorkflowMutation` and `TaskOperation` endpoints sit behind an adaptive concurrency limit that is **on by default** (`Fleans:Admission`). It shrinks when the p95 latency of those requests passes a target (500 ms by default) and grows back slowly once the cluster keeps up, so an overloaded cluster answers `429 Too Many Requests` with `Retry-After: 1` instead of timing out:

```json
{ "error": "The cluster is at its admission limit. Retry later." }
```

Clients should retry a `429` after `Retry-After` seconds, with jitter. Keys and defaults: [Configuration reference](/fleans/reference/configuration/#admission-control).

### Authentication

The API requires JWT bearer tokens when `Authentication:Authority` is set. Without it the API starts only if you opt out with `Authentication:AllowAnonymous=true`, as the Compose bundle does (or in the `Development` environment), and then accepts anonymous requests. See [Authentication](/fleans/reference/authentication/) for configuration, provider walkthroughs, and client examples.
