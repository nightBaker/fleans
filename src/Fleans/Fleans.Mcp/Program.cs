using Fleans.Application;
using Fleans.Infrastructure;
using Fleans.Persistence.PostgreSql;
using Fleans.Persistence.Sqlite;
using Fleans.ServiceDefaults;
using Fleans.ServiceDefaults.Authorization;
using Fleans.ServiceDefaults.Clustering;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Authentication — opt-in: only enabled when Authentication:Authority is configured.
// Mirrors the Fleans.Api convention so the same Aspire / Helm parameter block can
// configure both services against the same IdP. The `Audience` defaults to
// "fleans-mcp" so a single IdP issues distinct audiences for the REST API and the
// MCP server (operators can override via Authentication:Audience).
var authAuthority = builder.Configuration["Authentication:Authority"];
var authEnabled = !string.IsNullOrEmpty(authAuthority);

// Outside Development a host without authentication must say so (Authentication:AllowAnonymous, #1176).
var anonymous = FleansAuthorizationExtensions.EnsureAuthenticationOrOptOut(
    builder.Configuration, builder.Environment, authEnabled, "Fleans.Mcp");

if (authEnabled)
{
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(opts =>
        {
            opts.Authority = authAuthority;
            opts.Audience = builder.Configuration["Authentication:Audience"] ?? "fleans-mcp";
            opts.RequireHttpsMetadata = builder.Configuration.GetValue("Authentication:RequireHttpsMetadata", true);
        });
}
// Role policies, the same as the REST API's (#1177): each tool names the policy its REST
// counterpart requires (McpAccess). With auth off every policy allows everyone.
var authorization = builder.Services.AddFleansRolePolicies(builder.Configuration, authEnabled);
if (authEnabled)
{
    authorization.SetFallbackPolicy(new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build());
}
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<Fleans.Mcp.McpAccess>();

// Application + Infrastructure services (same as Web project)
builder.Services.AddApplication();
builder.Services.AddInfrastructure();

// EF Core persistence — provider selected by Persistence:Provider config key (default: Sqlite)
// Note: grain storage registrations from AddEfCorePersistence are unused in this
// Orleans client, but splitting the registration is a future refactor.
builder.AddFleansPersistence();

// The orleans-redis client (and its /health check) only when the membership table is on Redis.
builder.AddFleansRedisClient(FleansHostKind.Client);

// Orleans client — gateway list from the silos' membership table (Fleans:Clustering:Provider, #885);
// under Aspire, Orleans' own config wires it instead.
builder.UseOrleansClient(clientBuilder => clientBuilder.AddFleansClustering(builder.Configuration));

// MCP server with Streamable HTTP transport
builder.Services.AddMcpServer()
    .WithHttpTransport()
    .WithToolsFromAssembly();

var app = builder.Build();

await app.EnsureDatabaseSchemaAsync();

if (authEnabled)
{
    app.UseAuthentication();
    app.UseAuthorization();
}
else if (anonymous)
{
    // Development, or Authentication:AllowAnonymous=true (local LLM clients on http://localhost).
    app.Logger.LogWarning(
        "Fleans.Mcp is exposing tools over HTTP WITHOUT authentication. DeployWorkflow accepts " +
        "arbitrary BPMN — do not expose this listener to untrusted networks.");
}

app.MapDefaultEndpoints();

var mcpEndpoint = app.MapMcp();
if (authEnabled)
{
    // RequireAuthorization() attaches the fallback policy explicitly. Without
    // this, the MCP endpoint group is invisible to the authorization fallback
    // (the endpoint is not produced via MapControllers / MapRazorComponents),
    // so the policy would not run and tools would stay anonymous.
    mcpEndpoint.RequireAuthorization();
}

app.Run();
