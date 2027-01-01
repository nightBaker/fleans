---
title: Authorization (roles)
description: The Fleans roles, how they are read from the token, and which API endpoints and Admin UI pages each role may use.
sidebar:
  order: 2
---

When [authentication](/fleans/reference/authentication/) is on, every caller also needs a **role**.
Fleans has three roles in a hierarchy, where each includes the ones below it, and five roles that
each grant one thing:

| Role | What it is for | Includes |
|------|----------------|----------|
| `admin` | Everything: disable and enable definitions; migrate and purge instances; approve, reject and retry deploy requests; edit custom-task settings; promote to other environments | `operator`, `user`, `deployer`, `debugger`, `worker`, `starter`, `viewer` |
| `operator` | Start and inspect instances; send messages and signals; complete or fail activities; run external-task workers of any task type | `user`, `worker`, `starter`, `viewer` |
| `user` | The tasklist: list, claim and complete user tasks, and unclaim or fail one you hold | — |
| `deployer` | Deploy definitions, directly or by submitting a deploy request, and use the editor | — |
| `debugger` | Use the instance page's **Debug** mode (step through the journal) | — |
| `worker` | Run [external-task workers](/fleans/guides/external-workers/) for the task types granted in the token, and nothing else | — |
| `starter` | Next release. Start instances and send messages and signals over REST, and nothing else: for an [integration](#integrations-that-only-start-processes) that hands work to a process | — |
| `viewer` | Next release. Read definitions, instances and their variables, deploy requests, the custom-task catalog and lifecycle events, and change nothing: for [dashboards, auditors and monitoring](#read-only-access) | — |

`deployer` and `debugger` add to whatever else the caller has. A token with `operator` and `deployer`
can do both. `deployer` alone is enough for a pipeline that calls `POST /Definitions/deploy` directly; the
[`fleans` CLI](/fleans/guides/gitops/) also reads the deployed versions, so it needs `operator` too (Next release: or `viewer`). `debugger` alone opens no
page: the instance page needs `operator` (Next release: or `viewer`), so give a person `operator` and `debugger`.

A signed-in caller with none of these roles gets `403 Forbidden` from every API endpoint and an
*Access denied* page in the Admin UI. Anonymous API calls still get `401 Unauthorized`.

**With authentication off, roles are not checked.** Every endpoint and page stays open, as before.

## Where roles come from

Fleans reads roles from one claim of the token, `Authentication:RoleClaim`, default `roles`. Each role
is a separate value of that claim (a JSON array in the token). Role names are case-sensitive: `Admin`
is not `admin`. Set the same claim name on the API (`Fleans.Api`), the Admin UI (`Fleans.Web`) and
the MCP server (`Fleans.Mcp`).

```json
{
  "Authentication": {
    "Authority": "https://your-idp.example.com/realms/fleans",
    "RoleClaim": "roles"
  }
}
```

Environment variable: `Authentication__RoleClaim=roles`.

### Identity providers

- **Keycloak** puts realm roles under `realm_access.roles`, which Fleans does not read. Create realm
  roles `admin`, `operator`, `user`, `deployer`, `debugger` and `worker` (Next release: also `starter` and `viewer`), then add a **User Realm Role** mapper to the `fleans-api` and
  `fleans-web` clients with *Token Claim Name* `roles`, *Multivalued* on, and *Add to ID token*,
  *access token* and *userinfo* on. Keycloak also puts only `account` in the access token's `aud`
  by default, which the API and the MCP server reject (`401 invalid_token`). Add an **Audience**
  mapper (*Included Client Audience* `fleans-api`, *Add to access token* on) to every client that
  calls the API — `fleans-api`, each worker client, any script or service — and one with `fleans-mcp`
  to the clients that call the MCP server. A shared client scope with these mappers, set as a
  default scope, saves repeating them per client.
- **Microsoft Entra ID** sends app roles in the `roles` claim. Define app roles with the values
  `admin`, `operator`, `user`, `deployer`, `debugger` and `worker` (Next release: also `starter` and `viewer`) on the app registration and assign them to users, groups or service
  principals.
- **Auth0** needs an Action that copies the user's roles into a claim. If the claim name is
  namespaced (for example `https://fleans/roles`), set `Authentication:RoleClaim` to it.

Service accounts need a role too. A CI pipeline that deploys needs `deployer`, plus `operator` when it uses the `fleans` CLI (Next release: or `viewer`). An
[external-task worker](/fleans/guides/external-workers/) (`Fleans__ExternalTaskWorker__AccessToken`, or
`Fleans__ExternalTaskWorker__ClientCredentials__*` to [get the token itself](/fleans/guides/external-workers/#1-reach-the-api))
needs `worker` and a [task-type grant](#external-task-workers) (or `operator`, which may run every task type). Another environment's Admin UI that [promotes](/fleans/guides/deployments/#environments-and-promotion)
versions here calls `POST /Deployments/requests` and reads `/Definitions/latest` and `/Deployments/requests`,
so its client-credentials identity needs `deployer` and `operator` (Next release: `viewer` is enough instead of `operator`).

## API endpoints

`/health` and `/alive` stay anonymous.

`debugger` grants no API endpoint: the debugger is part of the Admin UI.

| Endpoint | `user` | `operator` | `deployer` | `admin` |
|----------|:------:|:----------:|:----------:|:-------:|
| `GET /UserTasks`, `GET /UserTasks/{id}` | ✓ | ✓ | | ✓ |
| `POST /UserTasks/{id}/claim`, `/complete` | ✓ | ✓ | | ✓ |
| `POST /UserTasks/{id}/unclaim`, `/fail` | the user holding the claim | ✓ | | ✓ |
| `POST /UserTasks/{id}/cancel` | | ✓ | | ✓ |
| `POST /Execution/start`, `/message`, `/signal` — also `starter` (Next release) | | ✓ | | ✓ |
| `POST /Execution/evaluate-conditions` | | ✓ | | ✓ |
| `POST /Execution/complete-activity`, `/fail-activity` | | ✓ | | ✓ |
| `GET /Execution/{instanceId}/activities/{activityInstanceId}/variables` — also `viewer` (Next release) | | ✓ | | ✓ |
| `GET /Instances/{id}/state` — also `viewer` (Next release) | | ✓ | | ✓ |
| `GET /Definitions`, `/Definitions/latest`, `/Definitions/{key}/instances`, `/Definitions/{key}/{version}/instances`, `/Definitions/{key}/versions/{from}/migration-preview` — also `viewer` (Next release) | | ✓ | | ✓ |
| `GET /custom-tasks`, `GET /custom-tasks/{taskType}` — also `viewer` (Next release) | | ✓ | | ✓ |
| `GET /Deployments/requests`, `/Deployments/requests/{id}`, `/Deployments/requests/{id}/bpmn` — also `viewer` (Next release) | | ✓ | | ✓ |
| External-task worker gRPC service (`Subscribe`, `CompleteTask`, `FailTask`, …) — also `worker` | | ✓ | | ✓ |
| [Lifecycle events](/fleans/guides/lifecycle-events/) gRPC service (`Subscribe`) — also `viewer` (Next release) | | ✓ | | ✓ |
| `POST /Definitions/deploy` | | | ✓ | ✓ |
| `POST /Definitions/disable`, `/enable` | | | | ✓ |
| `POST /Instances/purge`, `/Instances/{id}/migrate`, `/Instances/migrate` | | | | ✓ |
| `PUT /custom-tasks/{taskType}/allowed-processes` | | | | ✓ |
| `POST /Deployments/requests` (submit), `/{id}/withdraw` | | | ✓ | ✓ |
| `POST /Deployments/requests/{id}/approve`, `/reject`, `/retry` | | | | ✓ |

Submitting a deployment request needs `deployer` (or `admin`) because, when
`Fleans__Deployments__RequiredApprovals` is `0`, the request deploys at once.

`worker` grants only the external-task worker gRPC service: every REST endpoint returns `403` to a
token whose only role is `worker`, and the Admin UI shows *Access denied*.

The token role `worker` is unrelated to the silo role `Worker` (`Fleans__Role=Worker`, the silo
that runs script tasks and the read-model projector — see [Deployment](/fleans/reference/deployment/)).
One is who a caller is, the other is what a silo hosts.

## Integrations that only start processes

:::note[Next release]
The `starter` role is not in the current release. Until then such a client needs `operator`, which
can also read every instance's variables and complete any activity.
:::

Give a system that only starts processes or sends messages and signals its own identity with the
`starter` role. It may call `POST /Execution/start`, `/message` and `/signal`; every other REST
endpoint and the worker gRPC service refuse it, the MCP tools fail with *Access denied*, and the Admin
UI shows *Access denied*. The responses carry instance ids, never state or variables.

`starter` is not limited to certain processes. A leaked token cannot read data, but it can start any
process and send any message or signal, with variables of its choice. Treat the token as a secret, and
do not let a message alone prove something such as a payment: check it with the system that owns it.

## Read-only access

:::note[Next release]
The `viewer` role is not in the current release. Until then a read-only client needs `operator`, which
can also start instances, send messages and complete any activity.
:::

Give a dashboard, an auditor or a lifecycle-event subscriber the `viewer` role. It may call the `GET`
endpoints marked in the table above, subscribe to lifecycle events, use the MCP tools that list and
inspect, and open the Admin UI's operations pages, where the buttons that change something are hidden.
Every other call returns `403`. The tasklist (`/UserTasks`) is not included: add `user` for that.

`viewer` is not limited to certain processes: it reads every instance's variables, which may hold
personal or payment data. Grant it as you would grant read access to the database.

## External-task workers

A gRPC worker receives its tasks' inputs and variables, and its result is written into the workflow,
so give each worker host its own client-credentials identity with the `worker` role and only the
task types it runs ([#1168](https://github.com/nightBaker/fleans/issues/1168)):

- **Task-type grants.** A token with only `worker` may subscribe to the task types listed in the
  `fleans_task_types` claim (rename it with `Authentication:TaskTypesClaim`). Send one claim value per
  grant (a JSON array) or space-separated values in one string. A grant is a task type
  (`charge-card`, matched case-insensitively), or a prefix ending in `*`: `payments.*` covers
  `payments.charge`, `rest:*` covers the `rest:*` wildcard subscription and every `rest:` type, and
  `*` covers everything. A `Subscribe` with any type outside the grants fails with
  `PermissionDenied` and connects nothing. `operator` and `admin` may run every task type.
- **Tasks belong to the identity that received them.** A task reported over gRPC with
  `CompleteTask`, `FailTask` or `DeferTask` by a different identity than the one it was dispatched
  to fails with `PermissionDenied` and changes nothing. The identity is the token's `sub` (for
  client credentials, the client's service account, so all replicas of one worker host share it),
  else its client id. A token with neither cannot connect.
- **The catalog shows who connected.** The worker name in the custom-task catalog and the logs
  is the name the worker sent followed by the token's client id (`client_id`, `azp` or `appid`,
  else `sub`), such as `fleans-plugins [plugins-host]`.
- **Grants are read when the worker connects.** Removing a task type or the role in your identity
  provider takes effect when the worker reconnects with a new token; restart the worker to apply
  it at once.
- **Deferred tasks are finished over REST.** After `DeferTask`, the outcome goes through
  `POST /Execution/complete-activity` or `/fail-activity`, which need `operator` and are not tied
  to the worker's identity. A worker host that defers tasks, like the Camunda external-task plugin,
  needs `operator`.

Example claims for a worker host that runs the REST caller and everything under `payments.`:

```json
{ "azp": "plugins-host", "roles": ["worker"], "fleans_task_types": ["rest:*", "payments.*"] }
```

In Keycloak, add a *Hardcoded claim* mapper (multivalued, claim name `fleans_task_types`) to the
worker's client. In Entra ID or Auth0, add the claim with a claims-mapping policy or an Action.

:::caution[Authentication off]
Without `Authentication:Authority` the worker endpoint is open: any client that reaches the API can
connect as a worker, read task variables and complete tasks. `Fleans.Api` logs a warning (EventId
14547) at startup. Use that only for local development.
:::

### Roles and the existing user checks

Roles only decide whether a caller may use an endpoint at all. The checks after that are unchanged:

- **User tasks.** A `user` may call `claim`, but the claim still succeeds only if the caller is the
  task's assignee, one of its candidate users, or in one of its candidate groups.
- **Deploy approvals.** An `admin` may call `approve`, but `Fleans__Deployments__ReviewerGroups` and
  the "not the requester" rule still apply.

## Admin UI pages

The side rail shows only the sections the signed-in user may open. Opening another page directly
shows *Access denied* without going back to the identity provider.

| Page | Needs |
|------|-------|
| Settings | signed in (any role or none) |
| Home (`/`) | `operator` (Next release: or `viewer`). A user with only `deployer` or `debugger` lands on *Access denied* after sign-in; a deployer can open `/editor` directly |
| Workflows, process instances, an instance's page, Deployments, Events, Knowledge | `operator` (Next release: or `viewer`) |
| Editor | `deployer` or `admin` |
| Custom Tasks (`/admin/custom-tasks`), Environments board (`/deployments/environments`) | `admin` |

Buttons on these pages are hidden from callers without the role they need:

- `operator` or `starter` (Next release): **Start** on Workflows; **Send message** and **Broadcast signal** on Events.
- `admin`: **Migrate**, **Promote**, **Disable** / **Enable** on Workflows; **Migrate** on an instance
  page; **Environments**, the review note, **Approve**, **Reject** and **Retry deployment** on Deployments.
- `deployer` or `admin`: **New** and **Edit** on Workflows (they open the editor); **Withdraw** on
  Deployments.
- `debugger` or `admin`: **Debug** on an instance page. Without it, `?debug=true` in the URL is ignored.

The Admin UI reads roles when you sign in. After a role is granted or removed in the identity
provider, sign out and sign in again.

There is no tasklist page in the Admin UI yet, so a user with only the `user` role sees just Settings.
Use the REST API for user tasks.

:::caution[The Admin UI calls the cluster directly]
The Admin UI talks to Orleans grains, not to the REST API. Its role checks protect people who use the
UI. They do not protect the cluster from anything else that can reach the Orleans gateway. Keep the
silos' gateway port on a private network. Checking roles inside the cluster itself is not part of
this release.
:::

A caller with only the `user` role sees its own work: `GET /UserTasks` lists the tasks assigned or offered to the caller (or, with `candidateGroup`, to one of the caller's groups), and `GET /UserTasks/{id}` answers `404` for a task the caller could neither claim nor holds. `operator` and `admin` see every task. Details: [REST API → User tasks](/fleans/reference/api/#user-task-endpoints).

## MCP server

The [MCP server](/fleans/reference/mcp-server/) (`Fleans.Mcp`) checks roles per tool, with the same role claim as the API:

| Tool | Needs |
|------|-------|
| `DeployWorkflow` | `deployer` or `admin` |
| every other tool (list and inspect definitions and instances) | `operator` or `admin` (Next release: or `viewer`) |

A call without the role fails with an *Access denied* tool error.

## Orleans Dashboard

`/dashboard` on the Admin UI shows grain and silo internals: it needs `admin`.

## Troubleshooting

| Symptom | Likely cause |
|---------|-------------|
| `403` on every endpoint with a valid token | The token has no `admin`, `operator`, `user` or `deployer` value (`worker` alone opens only the worker gRPC service. Next release: `starter` alone opens only start, message and signal, `viewer` alone only reads) in `Authentication:RoleClaim`. Decode the token and check the claim's name and values. |
| `403` only on deploy | The caller has no `deployer` (or `admin`) role. |
| `403` only on disable, enable, migrate or purge | The caller is an `operator`. These need `admin`. |
| Worker `Subscribe` fails with `PermissionDenied` | The token has only `worker`, and a task type the host registers is missing from `fleans_task_types` (or `Authentication:TaskTypesClaim`). The error names the missing types. |
| Worker `CompleteTask` fails with `PermissionDenied` | Another identity received the task. Every replica of a worker host must present the same identity: the token's `sub` (with client credentials, the client's service account), or its client id when the token has no `sub`. In practice, give all replicas the same client credentials. |
| Admin UI shows *Access denied* after sign-in | The ID token or UserInfo has no role: with Keycloak, turn on *Add to ID token* or *Add to userinfo* on the roles mapper. Or the user has only `deployer` or `debugger`, which don't open the home page: a deployer opens `/editor`. |
| Roles are in the token but still `403` | The values differ in case (`Admin`), or the roles are nested, like Keycloak's `realm_access.roles`. Fleans reads only one top-level claim. |
