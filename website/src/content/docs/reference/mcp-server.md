---
title: MCP server
description: Connect an AI agent to Fleans over the Model Context Protocol — the endpoint, the tools, authentication, how to reach it on Helm and Docker Compose, and how to turn it off.
---

`fleans-mcp` is a [Model Context Protocol](https://modelcontextprotocol.io/) server. An MCP client,
such as an AI assistant or a coding agent, uses it to deploy BPMN processes and to look at definitions
and instances. The Helm chart and the Compose bundle start it by default; nothing else in Fleans
depends on it.

## Endpoint

| | |
| --- | --- |
| URL | `http://<host>:<port>/` — the root path, not `/mcp` |
| Transport | Streamable HTTP |
| Container port | `8080`; the Helm chart serves it on `5200` |

## Tools

| Tool | What it does | Role it needs |
| --- | --- | --- |
| `DeployWorkflow` | Deploys BPMN XML. | `deployer` or `admin` |
| `ListDefinitions` | Lists deployed process definitions. | `operator` or `admin` (Next release: or `viewer`) |
| `ListInstances` | Lists the instances of a process, optionally by business id. | `operator` or `admin` (Next release: or `viewer`) |
| `GetInstanceState` | Returns one instance's activities, variables and timestamps. | `operator` or `admin` (Next release: or `viewer`) |

There is no tool that starts an instance, sends a message or completes a task: use the
[REST API](/fleans/reference/api/) for those.

## Reach it

**Helm.** The Service is `<fullname>-mcp` ([how the name is built](/fleans/guides/self-host-helm/#what-the-chart-deploys)):

```bash
kubectl port-forward -n fleans svc/fleans-mcp 5200:5200
```

Then point the MCP client at `http://localhost:5200/`.

**Docker Compose.** The bundle doesn't publish the port on the host. Publish it on loopback with an
override file next to `docker-compose.yaml`, then run `docker compose up -d`:

```yaml
# docker-compose.override.yaml
services:
  fleans-mcp:
    ports:
      - "127.0.0.1:5200:8080"
```

The MCP client's URL is `http://localhost:5200/`.

## Authentication

With `Authentication:Authority` set, every request needs a bearer token with the audience
`fleans-mcp` (not `fleans-api`) and a role from the table above. Configure your MCP client to send it
as an `Authorization: Bearer <token>` header. See [Authentication](/fleans/reference/authentication/)
and [Authorization](/fleans/reference/authorization/#mcp-server).

Without an authority the server runs anonymously, and only when `Authentication:AllowAnonymous=true`
says so: anyone who reaches the port can then deploy processes, which run scripts. Keep it on loopback
or a private network.

## Turn it off

- **Helm:** `mcp.enabled=false`.
- **Docker Compose:** remove the running container with `docker compose rm -sf fleans-mcp`, then give
  the service a profile that you never start, in the override file:

  ```yaml
  services:
    fleans-mcp:
      profiles: ["off"]
  ```

- **Your own containers:** don't run `fleans-mcp`.
