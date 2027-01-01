---
title: Authentication
description: Opt-in OIDC authentication for the Fleans REST API and Management UI.
sidebar:
  order: 2
---

The Fleans REST API supports **opt-in JWT bearer authentication** via any OIDC-compliant identity provider (Keycloak, Auth0, Microsoft Entra ID, etc.). Authentication is turned on by setting `Authentication:Authority`. Without it a host starts only in the `Development` environment, or when `Authentication:AllowAnonymous=true` says that running without authentication is intended; otherwise the API, the Admin UI and the MCP server refuse to start.

## Running without authentication

Local development and evaluation often don't need authentication, so it stays a configuration choice. It is an explicit one, though. With authentication off every endpoint is open to anyone who can reach it: deploying processes (which run scripts), starting instances, reading their variables.

- In `Development` (`ASPNETCORE_ENVIRONMENT=Development`, as under `dotnet run` and the Aspire AppHost) a host without `Authentication:Authority` starts and runs anonymously.
- Everywhere else, including the released images, such a host fails at startup with a message that names the missing setting. Set `Authentication__AllowAnonymous=true` to run anonymously on purpose. Each host then logs a warning at startup.

The released bundles make that choice visible: the Compose bundle ships `AUTH_ALLOW_ANONYMOUS=true` in its `.env` and publishes its ports on `127.0.0.1` only; the Helm chart refuses to render until you set `auth.authority` or `auth.allowAnonymous=true`.

## Quick start

Add the `Authentication` section to your `appsettings.json`:

```json
{
  "Authentication": {
    "Authority": "https://your-idp.example.com/realms/fleans",
    "Audience": "fleans-api",
    "RequireHttpsMetadata": true
  }
}
```

Once `Authority` is set, all API endpoints (`/Definitions/*`, `/Execution/*`, `/Instances/*`, `/UserTasks/*`, `/Deployments/*`, `/custom-tasks/*`) and the gRPC external-task service that [external workers](/fleans/guides/external-workers/) connect to require a valid `Authorization: Bearer <token>` header. Requests without a token receive `401 Unauthorized`. The token must also carry a Fleans role (`admin`, `operator`, `user`, `deployer`, `debugger`, `worker`; Next release: also `starter` and `viewer`); without one every endpoint answers `403 Forbidden`. See [Authorization (roles)](/fleans/reference/authorization/).

**Environment variable equivalent** (for Docker Compose or container deployments):

```bash
Authentication__Authority=https://your-idp.example.com/realms/fleans
Authentication__Audience=fleans-api
Authentication__RequireHttpsMetadata=true
```

## Configuration reference

| Key | Required | Default | Description |
|-----|----------|---------|-------------|
| `AllowAnonymous` | No | `false` | `true` lets a host without `Authority` start outside `Development`. Ignored when `Authority` is set. See [Running without authentication](#running-without-authentication). |
| `Authority` | Yes (to enable auth) | *(absent — auth disabled)* | OIDC issuer URL. When set, all API endpoints require a valid JWT. It must be **both** reachable from the API and MCP pods (they fetch `/.well-known/openid-configuration` from it) **and** equal to the `iss` claim of the tokens — see [Issuer and reachability](#issuer-and-reachability). |
| `Audience` | No | `fleans-api` (MCP server: `fleans-mcp`) | Expected `aud` claim in the JWT. One key for both hosts: setting it in shared configuration (the Helm chart's `extraEnv`, a shared env file) changes the API's and the MCP server's audience together. |
| `RequireHttpsMetadata` | No | `true` | Set to `false` only for local dev with an HTTP-only IdP (e.g., Keycloak dev mode). |
| `UserIdClaim` | No | `preferred_username` | JWT claim holding the acting user id for user-task claim and complete, and for submitting, approving, rejecting and withdrawing [deployment requests](/fleans/reference/api/#deployment-request-endpoints). A token without it gets `403` on those calls. Its values must match what your BPMN `camunda:assignee` / `camunda:candidateUsers` contain. `sub` and `oid` are found although the token handler renames them; no other renamed claim is. The Admin UI reads the same key for the name it records on deployment reviews. **Use a claim users cannot change**: some identity providers let users edit `preferred_username`, and a user who takes a colleague's name can then claim that colleague's tasks. Either make the username read-only in the identity provider or set this to `sub` (or `oid` on Entra ID). The API logs a warning at startup while the key is unset. |
| `RoleClaim` | No | `roles` | JWT claim holding the caller's Fleans roles (`admin`, `operator`, `user`, `deployer`, `debugger`, `worker`; Next release: also `starter` and `viewer`), one claim entry per role. Read by the API, the Admin UI and the MCP server: set the same value on all three. See [Authorization (roles)](/fleans/reference/authorization/). |
| `TaskTypesClaim` | No | `fleans_task_types` | JWT claim listing the task types a `worker`-only caller may run over gRPC. See [External-task workers](/fleans/reference/authorization/#external-task-workers). |
| `GroupsClaim` | No | `groups` | JWT claim holding the caller's groups for `candidateGroups` checks and [deploy reviewer groups](/fleans/guides/deployments/#who-may-approve) (one claim entry per group). Also read by the Admin UI from the sign-in (ID token or UserInfo). `roles` and `role` don't work here on the API: its token handler renames those two claims. To restrict by role, have the identity provider repeat the roles under another claim name — see [Who may approve](/fleans/guides/deployments/#who-may-approve). |

### Issuer and reachability

Fleans has no separate metadata address or valid-issuer setting: the API and the MCP server
download the signing keys from `Authority` and accept only tokens whose `iss` equals the issuer
that discovery document names. So the URL you set must work from inside the cluster **and** be the
URL the IdP writes into tokens. This is the usual failure on Kubernetes: clients get tokens from the
public IdP URL (`https://idp.example.com/realms/fleans`), while the pods can only reach an internal
one (`http://keycloak.idp.svc:8080/realms/fleans`). Either way one side fails — the pods can't fetch
the keys, or every token is rejected with `invalid_token` (issuer). Make the public URL resolvable
and reachable from the pods (split-horizon DNS, or hairpin through the Ingress), or configure the
IdP to issue tokens with the internal URL as its issuer (Keycloak: `KC_HOSTNAME`), and set
`Authority` to that one URL everywhere.

## Behavior when enabled

- **All API endpoints** (`/Definitions/*`, `/Execution/*`, `/Instances/*`, `/UserTasks/*`, `/Deployments/*`, `/custom-tasks/*`) and the **gRPC external-task service** require a valid `Authorization: Bearer <token>` header. Unauthenticated requests receive `401 Unauthorized`. A worker sends its token from `Fleans__ExternalTaskWorker__AccessToken`, `Fleans__ExternalTaskWorker__ClientCredentials__*` or `AccessTokenProvider`; it needs the `worker` role with a [task-type grant](/fleans/reference/authorization/#external-task-workers), or `operator` / `admin`, which may run every task type.
- **Each endpoint needs a role.** `user` reaches the tasklist, `operator` also runs and inspects instances, `viewer` (Next release) only inspects them, `deployer` deploys, `admin` does all of that and manages the cluster. A caller without the endpoint's role receives `403 Forbidden`. The full table is in [Authorization (roles)](/fleans/reference/authorization/).
- **The MCP server** (`Fleans.Mcp`) reads the same `Authentication` keys and enforces bearer tokens on its MCP endpoint with audience `fleans-mcp`. Its tools need roles too: `deployer` (or `admin`) for `DeployWorkflow`, `operator` (or `admin`; Next release: or `viewer`) for the others. The Aspire AppHost and the Helm chart pass one `Authority` to the API, the MCP server and the admin UI.
- **Health endpoints** (`/health`, `/alive`) remain anonymous — they are exempt so that load balancers and orchestrators can probe without credentials. See [`Fleans.ServiceDefaults/Extensions.cs`](https://github.com/nightBaker/fleans/blob/main/src/Fleans/Fleans.ServiceDefaults/Extensions.cs) for the implementation.
- **Swagger UI** (`/swagger`) is served only when `ASPNETCORE_ENVIRONMENT=Development`; the released images don't set it, so they have no Swagger UI.
- **User-task identity comes from the token.** `POST /UserTasks/{id}/claim` and `/complete` act as the user in the `UserIdClaim` claim (default `preferred_username`). The body `UserId` field is optional. If you send it and it differs from the token, the request fails with `403 Forbidden`, so a caller can't act as another user. Body-supplied `UserGroups` are ignored; groups come from the `GroupsClaim` claim. A token without the user-id claim also gets `403`. This applies to releases after v0.5.0 ([#793](https://github.com/nightBaker/fleans/issues/793)). v0.5.0 and earlier trust the body `UserId` even under JWT.

<figure class="arch-diagram" style="--arch-ratio: 480 / 738; max-width: 520px; margin-inline: auto">
  <iframe data-arch-src="/fleans/diagrams/api-jwt-auth.html" src="/fleans/diagrams/api-jwt-auth.html?embed=1" title="API JWT authentication sequence" loading="lazy"></iframe>
  <figcaption>With <code>Authentication:Authority</code> set, every API call carries a bearer token; user-task claims take candidate groups from the token's <code>groups</code> claim. <a href="/fleans/diagrams/api-jwt-auth.html" target="_blank" rel="noopener">Open interactive diagram ↗</a></figcaption>
</figure>

## Identity providers

### Keycloak

```bash
# 1. Start Keycloak dev instance on host port 8180
#    (8080 and 8081 are taken by the Quick Start bundle's admin UI and API)
docker run -p 8180:8080 \
  -e KC_BOOTSTRAP_ADMIN_USERNAME=admin \
  -e KC_BOOTSTRAP_ADMIN_PASSWORD=admin \
  quay.io/keycloak/keycloak:latest start-dev

# 2. Create realm "fleans", client "fleans-api" with client credentials grant.
#    Create realm roles admin / operator / user / deployer / debugger / worker, give the
#    client's service account "admin", and add to the client's dedicated scope:
#      - a "User Realm Role" mapper, token claim name "roles" (multivalued);
#      - an "Audience" mapper, Included Client Audience "fleans-api", Add to access token on.
#        Without it Keycloak issues aud "account" and the API answers 401 invalid_token.
#    See /fleans/reference/authorization/#identity-providers.

#    Then create a second client, "fleans-web", for the admin UI: see "IdP client registration"
#    below. Its redirect URI on this machine is http://localhost:8080/signin-oidc.
```

**3. Point the Compose bundle at it.** `localhost` inside a container is the container itself, so the
authority needs a name that works from the containers *and* from your machine. This example uses
`host.docker.internal`: Docker Desktop resolves it on both sides; on Linux, add
`127.0.0.1 host.docker.internal` to `/etc/hosts` (the override below covers the containers). In the
bundle's `.env`:

```bash
AUTH_AUTHORITY=http://host.docker.internal:8180/realms/fleans
AUTH_CLIENT_ID=fleans-web
AUTH_CLIENT_SECRET=<secret of the fleans-web client>
AUTH_ALLOW_ANONYMOUS=false
```

`.env` has no variable for `RequireHttpsMetadata`, which this HTTP-only Keycloak needs off, so set it
in an override file next to `docker-compose.yaml`, then run `docker compose up -d`:

```yaml
# docker-compose.override.yaml — local trial only
x-http-idp: &http-idp
  environment:
    Authentication__RequireHttpsMetadata: "false"
  extra_hosts:
    - "host.docker.internal:host-gateway"

services:
  fleans-core: *http-idp
  fleans-management: *http-idp
  fleans-mcp: *http-idp
```

**4. Get a token and call the API.** Ask for it through the same URL as the authority, because
Keycloak writes that host into the token's `iss`:

```bash
TOKEN=$(curl -s -X POST http://host.docker.internal:8180/realms/fleans/protocol/openid-connect/token \
  -d "grant_type=client_credentials" \
  -d "client_id=fleans-api" \
  -d "client_secret=YOUR_SECRET" | jq -r '.access_token')

curl -X POST http://localhost:8081/Definitions/deploy \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $TOKEN" \
  -d '{"BpmnXml":"..."}'
```

### Other OIDC providers

Configuration is identical — set `Authority` to your provider's issuer URL (Fleans appends `/.well-known/openid-configuration` itself) and `Audience` to the configured client/API identifier. Provider-specific walkthroughs will be added as contributors submit them.

## Client examples

### curl

```bash
# Obtain a token from your identity provider, then:
TOKEN="<your-jwt-token>"

curl -X POST http://localhost:8081/Execution/start \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $TOKEN" \
  -d '{"WorkflowId":"my-process"}'
```

### .NET HttpClient

Use a `DelegatingHandler` to attach the bearer token automatically on every outgoing request:

```csharp
public class BearerTokenHandler : DelegatingHandler
{
    private readonly ITokenProvider _tokenProvider;

    public BearerTokenHandler(ITokenProvider tokenProvider)
        => _tokenProvider = tokenProvider;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await _tokenProvider.GetTokenAsync(cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await base.SendAsync(request, cancellationToken);
    }
}

// Registration (e.g., in Program.cs):
builder.Services.AddTransient<BearerTokenHandler>();
builder.Services.AddHttpClient<IFleansClient, FleansClient>(client =>
{
    client.BaseAddress = new Uri("http://localhost:8081");
})
.AddHttpMessageHandler<BearerTokenHandler>();
```

## Management UI

The `Fleans.Web` Blazor admin UI supports the same opt-in pattern via OIDC Authorization Code flow with PKCE, persisting the resulting identity in a session cookie. It is off only when you opt out: without `Authentication:Authority` the UI starts only with `Authentication:AllowAnonymous=true` (the Compose bundle sets it) or in the `Development` environment, and then runs unauthenticated.

### Why a different flow than the API?

Browser users don't hold raw JWTs. The canonical pattern for server-side web apps is OIDC Authorization Code flow with PKCE, which exchanges the authorization code for tokens server-side and persists the identity in an encrypted session cookie. The API uses bearer JWTs because its callers are scripts and services that *do* hold tokens; the UI uses cookies because its callers are humans in browsers.

### Config block (Management UI)

```json
{
  "Authentication": {
    "Authority":             "https://your-idp.example.com/realms/fleans",
    "ClientId":              "fleans-web",
    "ClientSecret":          "<from-IdP>",
    "RequireHttpsMetadata":  true,
    "CookieExpireMinutes":   60,
    "KnownProxies":          [],
    "KnownNetworks":         []
  }
}
```

Sign-in is on when **both** `Authority` and `ClientId` are set (same key namespace as the API). An `Authority` without a `ClientId` is a half-configured sign-in, so `Fleans.Web` **fails at startup** with "Authentication:Authority is set but Authentication:ClientId is not". With no `Authority` at all the admin UI starts only in `Development` or with `Authentication:AllowAnonymous=true` (see [Running without authentication](#running-without-authentication)). The shipped `appsettings.json` carries no `Authentication` block; a documented copy lives at [`src/Fleans/Fleans.Web/appsettings.example.jsonc`](https://github.com/nightBaker/fleans/blob/main/src/Fleans/Fleans.Web/appsettings.example.jsonc) and is not loaded at runtime.

| Key | Required | Default | Description |
|-----|----------|---------|-------------|
| `Authority` | Yes (to enable auth) | *(absent — starts only in `Development` or with `AllowAnonymous=true`)* | OIDC issuer URL. |
| `ClientId` | Yes when `Authority` is set | *(absent)* | OAuth client id registered with the IdP. Must be a confidential client. An `Authority` without it fails startup. |
| `ClientSecret` | Yes when auth on | — | Confidential-client secret. Use `dotnet user-secrets` in dev; env var `Authentication__ClientSecret` (or a Secret/Key Vault binding) in prod. **Never commit.** |
| `RequireHttpsMetadata` | No | `true` | Set to `false` only for local Keycloak dev mode (HTTP). |
| `CookieExpireMinutes` | No | `60` | Sliding session cookie lifetime. Mirror the IdP's access-token / management-page session lifetime so admin sessions in the UI and tokens used against the API don't drift apart. |
| `KnownProxies` | No | `[]` | Reverse-proxy IP addresses trusted to set `X-Forwarded-For` / `X-Forwarded-Proto`. Empty list = headers ignored. |
| `KnownNetworks` | No | `[]` | Same as above but accepts CIDR ranges (e.g. `10.0.0.0/8`). |

#### IdP client registration

Register the admin UI at your identity provider (Entra ID, Auth0, Keycloak, …) as follows:

| Setting | Value |
|---|---|
| Client type | Confidential (it has a client secret) |
| Flow | Authorization code with PKCE |
| Redirect URI | `https://<admin-ui-host>/signin-oidc` |
| Post-logout redirect URI | `https://<admin-ui-host>/signout-callback-oidc` |
| Scopes | `openid profile email` |
| Roles | In the ID token or UserInfo, in the claim that [`Authentication:RoleClaim`](/fleans/reference/authorization/) names |

The admin UI must be served over **HTTPS** once sign-in is on: its session cookie is `Secure`-only, and
a browser drops such a cookie on plain `http://` (except on `localhost`), so nobody can sign in. Behind
a proxy that terminates TLS, also set [`KnownProxies` or `KnownNetworks`](#reverse-proxies).

**Environment variable equivalent** (for Docker Compose or container deployments):

```bash
Authentication__Authority=https://your-idp.example.com/realms/fleans
Authentication__ClientId=fleans-web
# In production, source the secret from a Secret/Key Vault binding, not a literal
Authentication__ClientSecret=...
```

### Behaviour when enabled

- **Every page** is wrapped in `<AuthorizeRouteView>`. Unauthenticated requests trigger an OIDC challenge → IdP login → callback to `/signin-oidc` → session cookie issued → bounce to the originally-requested URL (deep links preserved).
- **Orleans Dashboard at `/dashboard`** is gated by an explicit middleware branch — Orleans' dashboard middleware does not honour `[Authorize]`, so the guard fires before `MapOrleansDashboard`.
- **The top bar** shows a `Signed in as <preferred_username>` chip with a `Sign out` button. The button submits an antiforgery-protected POST to `/Account/Logout` that clears both the cookie and the IdP session.
- **`/health`, `/alive`** stay anonymous (operator probes are unaffected).
- **`/Account/Login?returnUrl=…`** validates `returnUrl` against an inline `IsLocalUrl` predicate (same shape as `IUrlHelper.IsLocalUrl`). Open-redirect attacks (`/\evil.com`, `//evil.com`, absolute URLs, leading whitespace) collapse to `/`; well-formed local paths pass through.

### Multi-instance deployments

When `Fleans.Web` uses Redis for cluster membership (`Fleans__Clustering__Provider` unset or `Redis`, the default, as in the Compose bundle), it persists ASP.NET Data Protection keys to that `orleans-redis` connection, so cookies issued by replica A decrypt on replica B. With another clustering provider (for example `Postgres`), the Web host registers no Redis connection and keeps the keys in its own container: run a single `fleans-web` replica, and expect users to sign in again after it restarts.

### Reverse proxies

If `Fleans.Web` sits behind a reverse proxy or ingress that terminates TLS, populate `KnownProxies` (or `KnownNetworks` for CIDR ranges) so `X-Forwarded-For` / `X-Forwarded-Proto` are honoured when constructing OIDC redirect URIs. Empty defaults are deliberately strict — without an explicit allowlist the framework discards the headers, preventing host-spoofing from untrusted networks. Without it, the IdP sees an `http://` redirect URI behind an HTTPS ingress and rejects the sign-in (`redirect_uri_mismatch`).

Both keys are lists. As environment variables, give each entry an index:

```bash
Authentication__KnownNetworks__0=10.0.0.0/8
Authentication__KnownNetworks__1=172.16.0.0/12
Authentication__KnownProxies__0=192.168.1.10
```

On the Helm chart, set them under `extraEnv` (see [Self-host with Helm](/fleans/guides/self-host-helm/)). Use the address range your ingress controller's pods run in. These keys are read only by `Fleans.Web`, and only when its authentication is on.

### Local dev

A copy-paste Keycloak quickstart (Docker run, realm JSON, `dotnet user-secrets` commands, sample user) lives at [`tests/manual/30-web-auth/keycloak-dev.md`](https://github.com/nightBaker/fleans/blob/main/tests/manual/30-web-auth/keycloak-dev.md). The full manual test plan (login round-trip, dashboard guard, open-redirect attack table, antiforgery on logout) is at [`tests/manual/30-web-auth/test-plan.md`](https://github.com/nightBaker/fleans/blob/main/tests/manual/30-web-auth/test-plan.md).

### Roles

Pages need a role too: Settings needs only a sign-in, the operations pages need `operator` (Next release: or `viewer`), the editor
needs `deployer` or `admin`, Custom Tasks and the environments board need `admin`, and the instance
page's Debug mode needs `debugger` or `admin`. The side rail shows only the sections
the user may open, and a signed-in user without the page's role sees *Access denied* rather than
another sign-in. The roles are read from the ID token or UserInfo through `Authentication:RoleClaim`.
See [Authorization (roles)](/fleans/reference/authorization/#admin-ui-pages).

## Testing & troubleshooting

The manual regression test plans for authentication live at:
- API: [`tests/manual/28-api-auth/test-plan.md`](https://github.com/nightBaker/fleans/blob/main/tests/manual/28-api-auth/test-plan.md) — verifies the API works unauthenticated with `AllowAnonymous=true`, returns `401` when auth is on and no token is provided, and accepts valid tokens.
- Management UI: [`tests/manual/30-web-auth/test-plan.md`](https://github.com/nightBaker/fleans/blob/main/tests/manual/30-web-auth/test-plan.md) — verifies anonymous browse is allowed when authentication is opted out, every page (and `/dashboard`) returns 302 → IdP when auth is on, login round-trip preserves deep-link query strings, the open-redirect guard rejects every canonical attack input, and `/Account/Logout` is antiforgery-protected.

**Common errors:**

| Symptom | Likely cause |
|---------|-------------|
| `401` with no `WWW-Authenticate` response header | `Authority` URL is unreachable or the OIDC discovery endpoint returned an error at startup |
| `401` with `invalid_token` in `WWW-Authenticate` | `Audience` mismatch — the token's `aud` claim doesn't match the configured value — Keycloak issues `aud` `account` until the client has an Audience mapper (see [Identity providers](/fleans/reference/authorization/#identity-providers)); or issuer mismatch: the token's `iss` is not the `Authority` URL (see [Issuer and reachability](#issuer-and-reachability)) |
| `401` on `/health` or `/alive` | Not expected — these endpoints are always anonymous; check for a reverse proxy stripping the path |
| `403` `UserId does not match the authenticated user` on claim/complete | The body `UserId` differs from the token's `UserIdClaim` value. Omit `UserId` or send the token's value |
| `403` on every endpoint with a valid token | The token has no Fleans role in `Authentication:RoleClaim`. See [Authorization (roles)](/fleans/reference/authorization/#troubleshooting) |
| `403` `Authenticated user has no user id claim` on a user task or a deployment request (also from `fleans apply` or a promotion) | The token lacks the `UserIdClaim` claim. Add a mapper in your IdP or point `Authentication:UserIdClaim` at a claim the token carries |

## Related

- [Authorization (roles)](/fleans/reference/authorization/) — the `admin` / `operator` / `user` / `deployer` / `debugger` / `worker` roles (Next release: also `starter` and `viewer`) and the role-to-endpoint and role-to-page tables.

## See also

- [Observability](/fleans/reference/observability/) — health checks, metrics, logging, tracing, dashboards, alerting
- [Deployment](/fleans/reference/deployment/) — how to wire `Authentication:Authority` / `Authentication:Audience` (and the OIDC client id/secret for the admin UI) into Docker Compose, Kubernetes, and bare-VM deployments, including reverse-proxy + `KnownProxies` notes.
- [Helm Chart — Authentication](/fleans/guides/self-host-helm/#authentication-oidc-for-the-admin-ui-jwt-for-rest--mcp) — OIDC opt-in on the Helm chart.
