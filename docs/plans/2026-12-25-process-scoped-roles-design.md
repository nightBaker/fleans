# Process-scoped roles: grant a role for some processes only

**Status:** in progress (delivery steps 1 to 3 of 4 done) · **Date:** 2026-12-25 · **Issue:** [#1269](https://github.com/nightBaker/fleans/issues/1269)

## Problem

A role applies to every process. A `viewer` reads the variables of every team's instances, a
`starter` starts any process, an `operator` completes activities anywhere. Only `worker` is limited,
by task type (#1168).

## Decision

A second claim grants roles **per process definition key**, as `role:key` values:

```json
{
  "roles": ["user"],
  "fleans_process_roles": ["operator:orders-*", "viewer:billing"]
}
```

- `roles` keeps its meaning: a role listed there applies to all processes (a *global* role).
- `fleans_process_roles` adds roles for the matching keys only (*process* roles). It never narrows a
  global role: to scope a caller, remove the global role and grant the process one.
- The feature has a switch and is **off by default**.

This is access control between teams that trust each other's process models. It is not tenant
isolation: see [Limits](#limits). Multi-tenancy (#721, #1100) stays a separate feature.

### Switch and configuration

| Key | Default | Hosts | Meaning |
|---|---|---|---|
| `Authentication:ProcessRoles:Enabled` | `false` | Api, Web, Mcp | Read the process-role claim |
| `Authentication:ProcessRoles:Claim` | `fleans_process_roles` | Api, Web, Mcp | Its name |

Read at startup; a change needs a restart. Set the same values on all three hosts.

| State | Result |
|---|---|
| Off | The claim is ignored. A caller with only process roles gets `403`, as a caller with no role does today. Everyone else is unaffected. |
| On, no claim in the token | Global roles only, exactly as today. |
| On, claim present | Global roles plus process roles. |
| `Authentication:Authority` unset | Every check allows everyone, whatever the switch says. |

So neither turning the switch off nor a misspelled claim name widens access: both only remove process
roles. A global role still applies in every state.

The process key is written to subscriptions and user tasks **whether or not the switch is on**.
Otherwise the instances already waiting when it is turned on would be invisible to process roles.

### Grants

- One claim value per grant (a JSON array) or space-separated values in one string, like
  `fleans_task_types`.
- Split at the first `:`. The role is one of `admin`, `operator`, `viewer`, `starter`, `deployer`,
  `debugger`. The key is an exact key, a prefix ending in `*`, or `*`.
- Both parts compare ordinally (case-sensitive), as roles and process keys do today.
- The role hierarchy holds within a grant: `operator:orders` includes viewing and starting `orders`.
- Any other value grants nothing and is logged as a warning, without the token.
- `user` and `worker` are not accepted. A user task is already limited by its assignment, and a
  worker by its task types.

There are no deny rules and no per-instance grants.

## What each role covers

| Process role | Allows, for its keys |
|---|---|
| `viewer` | Definitions, instances, variables, deploy requests, lifecycle events |
| `starter` | Start; send messages and signals |
| `operator` | The two above, complete/fail activities, evaluate conditions, all user tasks |
| `deployer` | Deploy, submit and withdraw deploy requests, open the process in the editor |
| `debugger` | Debug mode on an instance page (with `viewer`) |
| `admin` | All above; disable/enable, migrate, approve/reject/retry deploy requests |

Cluster-wide operations need the **global** role: purge, the custom-task catalog and its settings,
the environments board and promotion, Knowledge, the Orleans Dashboard, and the external-task worker
gRPC service. The last one matters: tasks of one type come from every process, so
`operator:orders-*` must not be able to subscribe to them.

The existing rules still apply on top: `ReviewerGroups`, "not the requester", and the user-task claim
rule.

## Responses

| Caller names | Outside the caller's keys |
|---|---|
| A process key (start, deploy, disable, list instances of a key) | `403`, whether or not the key exists |
| An id (instance, activity, user task, deploy request) | `404`, the same body as an unknown id |
| Nothing specific (lists, events) | Left out; counts and pages cover visible rows only |
| A message | Not delivered (`404`), the same as no subscriber |

gRPC uses `PermissionDenied` and `NotFound`; MCP tools fail with the matching tool error.

## Design

### ProcessScope

One value type carries the answer to "which keys":

```csharp
[GenerateSerializer]
public sealed record ProcessScope(
    [property: Id(0)] bool IsAll,
    [property: Id(1)] List<string> Keys,
    [property: Id(2)] List<string> Prefixes)
{
    public static ProcessScope All { get; }
    public static ProcessScope None { get; }
    public bool Contains(string processDefinitionKey);
}
```

`ProcessAccess` (`Fleans.ServiceDefaults/Authorization`) computes it from the caller and the policy of
the operation:

1. Authentication off, or a global role satisfies the policy → `All`.
2. Switch on → the keys of every process role that satisfies the policy.
3. Otherwise → `None`.

The policy → roles mapping, now inline in `AddFleansRolePolicies`, becomes one table that both the
policies and `ProcessAccess` read. The scope belongs to **one operation**: the caller above has
`orders-*` + `billing` for a read and `orders-*` for a start.

### Endpoints opt in

`[Authorize(Policy = ...)]` runs before the process is known, so it can only ask "does the caller have
this role for *any* process?". Letting the existing policies answer that would open every endpoint
that forgets to check the key. So:

- The existing policies keep requiring the **global** role.
- Endpoints that check the key use a new variant (`RequireViewerOfProcess`, …), which passes when the
  scope is not `None`.

An endpoint nobody converted answers `403` to a process role.

### The scope is an explicit argument

`IWorkflowQueryService`, `IWorkflowCommandService`, `IInstanceMigrationService` and
`ICompensationLogService` methods that touch a process take a required `ProcessScope` — no default
value, so a missed call site does not compile. Engine-internal callers pass `ProcessScope.All`.
The user-task commands are the exception: the controller first reads the task within the scope, and the
instance id it passes on comes from that row.

A write refuses in the service, not in the endpoint, so that REST, MCP and the Admin UI share the
check: `ProcessOutsideScopeException` for a key and `IdOutsideScopeException` for an id, which the
API's `GlobalExceptionHandler` turns into the `403` and `404` above and logs. A read refuses a key with
the same exception, from the controller, so every `403` has one body.

`All` returns before any lookup or predicate, so callers with global roles run the same queries as
today.

### Finding the key

- **Instance:** `ProcessDefinition.ExtractKeyFromId(ProcessDefinitionId)`. The id comes from the
  read-model row, or from the grain when the row is not projected yet, as `GetBpmnXml` does. Migration
  only moves an instance between versions of one process, so the key never changes and checking it
  before the call is safe.
- **Definition, deploy request, start-event registration:** the row has the key.
- **Deploy:** the key in the submitted BPMN, checked after parsing. Submitting a request parses it
  before looking for an open request with the same XML, which could be another team's.

Lists filter in SQL: equality or `IN` for exact keys, a substring comparison for prefixes. Not
`StartsWith`: EF makes it a `LIKE`, which ignores case on SQLite, so `orders-*` would open `Orders-1`.
The predicate is built by one helper in `Fleans.Persistence`. There are no grain calls per row.

### User tasks

`UserTaskState` gains `ProcessDefinitionKey`, set by `RegisterUserTaskEffect` from the definition.

- **Own work is not scoped.** A caller with the global `user` role lists, claims and completes tasks
  assigned or offered to them in any process, as today.
- **`operator` for a process** sees and handles every task of its processes: `IsOperator()` becomes
  "the operator scope contains the task's key". This covers unclaim, fail and cancel too.
- **`GET /UserTasks` for a caller with both:** a request for their own work (`assignee` is the caller,
  or `candidateGroup` is one of their groups) takes the first path; any other request lists the tasks
  of their processes. One path per request avoids an `OR` across the two filters, which the partial
  GIN indexes (#1222) would not serve.

### Messages

The receiver is known only inside `MessageCorrelationGrain`, so the check happens there, as for
`businessId` (#1238):

- `MessageSubscription` and `SubscribeMessageEffect` gain `ProcessDefinitionKey`.
- `DeliverMessage` takes the scope. A subscription outside it answers `null`, the same as no
  subscriber. The check comes before the in-flight and repeat branches, which would otherwise reveal
  the subscriber; [#1259](https://github.com/nightBaker/fleans/pull/1259) fixes that order for
  `businessId` and should land first.
- `StartEventLauncher` plans only the subscribed processes inside the scope.

**Idempotency keys.** `MessageDeduplicationGrain` returns the recorded outcome of an earlier send,
which may name another team's instances. The record gains the receiver's process key (planned starts
already have theirs). When any recorded process is outside the caller's scope, the send answers `409`
("the idempotency key is already in use") with no ids and does nothing. It is not "not delivered",
which would invite a retry that can never succeed.

### Signals

`SignalSubscription` and `SubscribeSignalEffect` gain `ProcessDefinitionKey`. `BroadcastSignal` takes
the scope, removes and delivers only the matching subscriptions, and leaves the rest waiting. The
delivered count covers the scope only. Signals thrown by a process use `ProcessScope.All`.

### Lifecycle events

`LifecycleEventFilter` gains the scope and `Matches` checks it against `WorkflowId`, so events outside
the scope never leave the silo. A `workflow_id` outside the scope fails with `PermissionDenied`. A
`workflow_instance_id` outside it receives no events. Grants are read when the stream opens, as for
workers.

### Migration

The target's key must be in the `admin` scope. In a batch, an instance outside the scope is reported
as not found: the report carries the source definition id, which would otherwise leak.

### Admin UI

- The process-role claim needs its own `ClaimActions.MapJsonKey`, like the role claim, or it is lost
  when it arrives only from UserInfo.
- Pages use the `…OfProcess` policies and pass the scope to every query, including refreshes.
- `canStart`, `isAdmin` and the other fields become scopes, computed once per page. A row's button
  asks `scope.Contains(key)`, which is in memory.
- `InstanceDebugger` reads `IEventStore` directly. It renders only after the page has loaded the
  instance within the `viewer` scope and its key is in the `debugger` scope.
- The editor checks the key when it opens a process and again on deploy, since the key can be edited.

### Logging and storage

- At startup each host logs whether process roles are on, and the claim name.
- A `403` by scope logs the operation, the process key and the client id at `Warning`. A `404` to a
  caller with process roles logs the operation, the id and the client id at `Information`: an id that
  does not exist looks the same, so it is not a sign of misuse. An instance of a batch migration is
  logged the same way. The API and Admin UI set this category to `Information` in `appsettings.json`,
  because their default level is `Warning`.
- New columns on `UserTasks`, `MessageSubscriptions`, `SignalSubscriptions` and
  `MessageDeduplications`: a Postgres migration, and a fresh database for existing setups (pre-1.0).
- The journal is unchanged.

## Compared with Camunda 7

Camunda 7 grants permissions per process definition key too, and also keeps assignees' access to their
own tasks separate. The differences are deliberate:

| | Camunda 7 | Fleans |
|---|---|---|
| Storage | Authorization table, edited in Admin | Token claim, edited in the IdP |
| Granularity | Individual permissions, also per instance | Role per key |
| Key match | Exact or `*` | Exact, prefix or `*` |
| Deny rules | `REVOKE`; its docs call it effectively unusable on PostgreSQL | None |
| Signal with a receiver the caller may not reach | The whole call fails | Delivered to the permitted ones |

Failing the whole signal would let any team break another's broadcast by subscribing to its name.

Source: [Authorization Service](https://docs.camunda.org/manual/7.24/user-guide/process-engine/authorization-service/);
signal behaviour from `SignalEventReceivedCmd` in the engine source.

## Alternatives rejected

- **A plain key list that narrows all roles** (`fleans_process_keys`, the issue's proposal). It cannot
  say "operator here, viewer there", and a missing claim means full access, so an IdP typo silently
  opens everything.
- **A grant table in Fleans.** Needs storage, an API and a UI, while roles already come from the IdP.
  `ProcessAccess` is the one place to change if it is needed later.
- **Scope in `RequestContext` or an ambient service.** A call that does not set it runs unchecked and
  nothing fails.
- **Checks in controllers only.** They cannot cover lists, messages or signals, and Web and MCP would
  repeat them.

## Limits

- **The engine is not checked, only its callers.** A process in scope may call a process outside it
  through a call activity and receive its output, or throw a signal that others catch. So
  `deployer:orders-*` can reach other processes by deploying a model that does. Deploy approvals are
  the control for that.
- **Names are shared.** Message names, correlation keys and signal names are still cluster-wide, so two
  teams can collide on them.
- **The Orleans gateway is not checked**, as today: keep it on a private network.
- **Changes in the IdP** take effect with a new token, a new sign-in to the Admin UI, or a reconnect of
  a lifecycle stream.

## Delivery

Each PR is safe to merge alone: the switch is off, and what is not converted refuses process roles.

1. **Foundation** (done): `ProcessScope`, `ProcessAccess`, the policy table, the switch, and process keys on
   subscriptions, user tasks and deduplication records, with the migration.
2. **Reads and user tasks** (done) in REST, and lifecycle events. The Admin UI and MCP pass
   `ProcessScope.All` until step 4, behind their global policies.
3. **Writes** (done) in REST: start, messages, signals, conditions, activities, deploy, disable/enable,
   migrate. The Admin UI and MCP pass `ProcessScope.All` here too.
4. **MCP and Admin UI**, then the user documentation.

The switch is documented on the website only in PR 4, when it covers every surface. PR 4 updates
`authorization.md` and `configuration.md` on the website, and `adding-an-api-endpoint.md`, `web-ui.md`
and `invariants.md` in `docs/conventions/`. The new invariant: *an entry point that touches a process
passes the caller's `ProcessScope`; `All` is for engine-internal calls*.

## Tests

- **Parsing:** exact, prefix, `*`, space-separated, malformed, wrong case, `user` and `worker` refused.
- **Switch:** each row of the state table above, for a caller with only process roles and one with
  global roles.
- **Role matrix:** `RoleAuthorizationTests` gains, for every action, a process role inside its key and
  one outside. An action without the row fails the test, as today.
- **Mixed grants:** `operator:orders-*` + `viewer:billing` reads both and changes only `orders-*`.
- **Lists:** counts and pages on SQLite and PostgreSQL; a prefix containing `_` or `%` matches
  literally.
- **Messages:** an out-of-scope subscriber stays subscribed and gives the same response as none, also
  during another delivery; a reused idempotency key returns `409` without ids.
- **Signals:** an in-scope subscriber receives, an out-of-scope one keeps waiting and receives the next
  unscoped broadcast.
- **Workers:** `operator:orders-*` cannot open the worker service.
- **Instances:** a foreign instance returns `404` before and after its row is projected.
- **Admin UI (E2E):** a scoped user sees only their processes; a direct link to a foreign instance, with
  and without `?debug=true`, shows not found.
