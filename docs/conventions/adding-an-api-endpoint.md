# Adding a REST API endpoint

The REST surface is split across controllers in `Fleans.Api/Controllers/` by concern, each with its own DI dependencies:

| Controller | Route prefix | Endpoints |
|---|---|---|
| `DefinitionsController` | `/Definitions` | deploy, list definitions, list instances by key, disable/enable a process, migration preview |
| `ExecutionController` | `/Execution` | start, message, signal, evaluate-conditions, complete-activity, fail-activity, variables of an active activity |
| `InstancesController` | `/Instances` | instance state, purge, migrate |
| `UserTasksController` | `/UserTasks` | list, get, claim, unclaim, complete, fail, cancel (+ user-task `[LoggerMessage]` declarations) |
| `DeploymentsController` | `/Deployments` | deployment requests: submit, list, get, approve, reject, withdraw, retry |
| `CustomTasksController` | `/custom-tasks` | the custom-task catalog |

## Conventions

- Add new endpoints to whichever controller's concern matches. Don't create a new controller unless the concern is genuinely new.
- Each controller takes only the services it needs (e.g. `UserTasksController` takes no BPMN converter).
- DTOs go in `Fleans.ServiceDefaults/DTOs/`.
- **Every action names a role policy** (#720). Roles: `admin` ⊇ `operator` ⊇ `user`, plus `deployer`, `debugger`, `worker`, `starter` and `viewer`, which grant one capability each and are included in `admin` (the last three in `operator` too). A read uses `RequireViewer` (#1267), an action that changes an instance `RequireOperator`, starting work `RequireStart`. `CustomTasksController` carries `RequireViewer` on the class (`RequireUserOfProcess` for `UserTasksController`), and an action that disables, migrates, purges or changes settings adds `[Authorize(Policy = FleansPolicies.RequireAdmin)]`. Stacked attributes AND together, so `DefinitionsController`, `DeploymentsController`, `InstancesController` and `ExecutionController` name a policy per action instead: their deploy actions use `RequireDeploy` (admin or deployer), which a controller-level `RequireOperator` would turn into operator-and-deployer. A policy refuses a caller who holds the role for some processes only (#1269); to admit them, name its `…OfProcess` variant and check the process: take `ProcessAccess.ScopeOf(User, <global policy>)`, pass it to the service, and answer `403` for a process key outside it or `404` for an id. A process key outside it is refused by `ProcessScope.Require` (in the controller for a read, in the service for a write) and an id by `NotFoundIn` in the controller (read) or `IdOutsideScopeException` in the service (write); `GlobalExceptionHandler` answers and logs both exceptions. Then add the endpoint's row (with the roles allowed, and what it does with a process role) to `Matrix` in `Fleans.Api.Tests/RoleAuthorizationTests.cs` and to the table in `website/src/content/docs/reference/authorization.md`. `EveryControllerAction_NamesARolePolicy` fails until both the attribute and the test row exist. With auth off the policies allow everyone, so dev mode is unaffected; `UseAuthorization` is therefore always in the pipeline, and a test host that maps controllers must call `AddFleansApiAuthorization(config, authEnabled: false)` + `UseAuthorization()` (see `AdmissionApiTests`).
- Admin UI (Fleans.Web) does NOT call HTTP API endpoints — it talks to Orleans grains directly via the `WorkflowEngine` service. Don't add API endpoints to back admin-UI features.

## Historical note — `/Workflow/*` prefix is gone

Pre-PR #587 a single `WorkflowController` exposed everything under `/Workflow/*`. The split moved each endpoint group to its own `/<ControllerName>/*` prefix. Existing consumers (self-host docs, manual test plans under `tests/manual/`) that hard-code `/workflow/*` must be updated to the new prefixes.
