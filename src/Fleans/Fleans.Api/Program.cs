using System.Threading.RateLimiting;
using Fleans.Api;
using Fleans.Api.Admission;
using Fleans.Api.Authorization;
using Fleans.Api.Hosting;
using Fleans.Application;
using Fleans.Application.ExternalTasks.Grpc;
using Fleans.Application.LifecycleEvents.Grpc;
using Fleans.Application.Logging;
using Fleans.Application.Placement;
using Fleans.Infrastructure;
using Fleans.Persistence.PostgreSql;
using Fleans.Persistence.Sqlite;
using Fleans.ServiceDefaults;
using Fleans.ServiceDefaults.Authorization;
using Fleans.ServiceDefaults.Clustering;
using Fleans.ServiceDefaults.Reminders;
using Fleans.Worker.Placement;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Dashboard;
using Orleans.EventSourcing.CustomStorage;
using Orleans.Runtime.Placement;

var builder = WebApplication.CreateBuilder(args);

// Native gRPC clients over cleartext need an HTTP/2-only endpoint (#1215): the image sets
// Fleans:Grpc:H2cPort=8082 next to its HTTP port 8080.
builder.AddGrpcH2cEndpoint();

// Add service defaults & Aspire components first
// This must be called before UseOrleans when running through Aspire
builder.AddServiceDefaults();

// Authentication — opt-in: only enabled when Authentication:Authority is configured
var authAuthority = builder.Configuration["Authentication:Authority"];
var authEnabled = !string.IsNullOrEmpty(authAuthority);
// Outside Development a host without authentication must say so (Authentication:AllowAnonymous, #1176).
FleansAuthorizationExtensions.EnsureAuthenticationOrOptOut(
    builder.Configuration, builder.Environment, authEnabled, "Fleans.Api");
if (authEnabled)
{
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(opts =>
        {
            opts.Authority = authAuthority;
            opts.Audience = builder.Configuration["Authentication:Audience"] ?? "fleans-api";
            opts.RequireHttpsMetadata = builder.Configuration.GetValue("Authentication:RequireHttpsMetadata", true);
        });
}

// Role policies (#720): admin ⊇ operator ⊇ user, read from Authentication:RoleClaim. Registered
// either way — controllers name the policies — but with auth off every policy allows everyone.
builder.Services.AddFleansApiAuthorization(builder.Configuration, authEnabled);

// User-task group (#588) and user-id (#793) resolvers: JWT-derived when auth is enabled, body-derived
// otherwise. Mirrors the IUserTaskFilterStrategy precedent — chosen by config at
// startup; controller takes the interface.
if (authEnabled)
{
    builder.Services.AddSingleton<IUserGroupResolver, JwtUserGroupResolver>();
    builder.Services.AddSingleton<IUserIdResolver, JwtUserIdResolver>();
    // External-task workers (#1168): the token names the worker and the task types it may run.
    builder.Services.AddSingleton<IExternalTaskWorkerAccess, JwtExternalTaskWorkerAccess>();
}
else
{
    builder.Services.AddSingleton<IUserGroupResolver, BodyUserGroupResolver>();
    builder.Services.AddSingleton<IUserIdResolver, BodyUserIdResolver>();
}

// Fleans:Role — controls which grain set this silo hosts. Validated against the
// allowed set at startup so a typo fails fast rather than silently drifting into
// a silo that hosts no grains. The role is also stamped onto the silo name so
// other silos (and the Orleans dashboard) can see it via membership.
// Api is not a silo: this host then runs as an Orleans client with no grains (REST only).
var roleRaw = builder.Configuration["Fleans:Role"] ?? "Combined";
var role = roleRaw.ToLowerInvariant();
if (role != "core" && role != "worker" && role != "combined" && role != "api")
{
    throw new InvalidOperationException(
        $"Fleans:Role must be one of 'Core', 'Worker', 'Combined', 'Api' (case-insensitive) — got '{roleRaw}'.");
}
var isSilo = role != "api";

// The orleans-redis client (and its /health check) only when a Redis-backed provider is configured.
builder.AddFleansRedisClient(isSilo ? FleansHostKind.Silo : FleansHostKind.Client);

if (!isSilo)
{
    // Orleans client, wired like Fleans.Web / Fleans.Mcp: the gateway list comes from the silos'
    // membership table (Fleans:Clustering:Provider); under Aspire, Orleans' own config wires it.
    // No stream provider: the REST endpoints only call grains and read the query database.
    builder.UseOrleansClient(clientBuilder => clientBuilder.AddFleansClustering(builder.Configuration));
}
else
{
    // With Fleans:Kubernetes:Enabled the silo name is the pod name (which must then start with the role).
    var siloName = FleansClusteringExtensions.ResolveSiloName(builder.Configuration, role);

    // Orleans silo configuration
    // Under Aspire the AppHost injects clustering through Orleans' own configuration.
    // Elsewhere AddFleansClustering wires the membership table from Fleans:Clustering:Provider (#885).
    // Streams use implicit subscriptions only, so no PubSubStore is registered (#911).
    builder.UseOrleans(siloBuilder =>
    {
        // Stamp the role into the silo name so membership gossip exposes it cluster-wide.
        siloBuilder.Configure<Orleans.Configuration.SiloOptions>(o => o.SiloName = siloName);

        // Membership table (Redis default | Postgres) + opt-in Kubernetes hosting. Fails fast on bad config.
        siloBuilder.AddFleansClustering(builder.Configuration);

        // Fleans reminders: Redis-backed for BPMN timer durability across silo restarts (#650).
        // Fails fast at startup if 'orleans-redis' connection string is missing.
        siloBuilder.AddFleansReminders(builder.Configuration);

        // Pluggable stream provider — reads Fleans:Streaming:Provider from config (default: redis)
        siloBuilder.AddFleanStreaming(builder.Configuration);

        // Opt-in Orleans load shedding at a silo CPU threshold (Fleans:LoadShedding).
        siloBuilder.AddFleansLoadShedding(builder.Configuration);

        // Dashboard data collection (UI served from Web project)
        siloBuilder.AddDashboard();

        // Structured workflow logging via RequestContext
        siloBuilder.AddIncomingGrainCallFilter<WorkflowLoggingScopeFilter>();

        // JournaledGrain event sourcing: use CustomStorage backed by EfCoreEventStore
        siloBuilder.AddCustomStorageBasedLogConsistencyProviderAsDefault();

        // Role-aware placement: the [CorePlacement] director and the [WorkerPlacement] filter.
        // Every silo registers both so a Core-only silo can still route worker grains to its
        // Worker siblings (and vice versa). Their fallback keeps test silos and Combined silos
        // working even when only a single silo exists.
        siloBuilder.AddPlacementDirector<CorePlacementStrategy, CorePlacementDirector>();
        siloBuilder.AddWorkerPlacementFilter();

        // Fail fast on Fleans:Role / placement-attribute mismatch (#457).
    });
}

// Add services to the container.
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

// Add services to the container.
builder.Services.AddControllers();
// External-task workers connect over gRPC (external_task_worker.proto), served on the same HTTP
// endpoint as REST: gRPC-Web over HTTP/1.1 everywhere, native gRPC where the endpoint speaks
// HTTP/2 (TLS, or the h2c endpoint from Fleans:Grpc:H2cPort). A message carries at most one
// variables document, so its size follows Fleans:Variables:MaxSizeBytes (twice it, for JSON
// escaping and the envelope) and never drops below gRPC's 4 MB default.
var maxVariablesBytes = builder.Configuration.GetValue<int?>($"{WorkflowVariablesOptions.SectionName}:MaxSizeBytes") ?? 1024 * 1024;
var maxGrpcMessageBytes = (int)Math.Min(int.MaxValue, Math.Max(4L * 1024 * 1024, 2L * maxVariablesBytes + 64 * 1024));
builder.Services.AddGrpc(o => o.MaxReceiveMessageSize = maxGrpcMessageBytes);
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddApplication();
builder.Services.AddInfrastructure();

// Rate limiting — opt-in: only enabled when RateLimiting section is configured
var rateLimitSection = builder.Configuration.GetSection("RateLimiting");
var rateLimitConfig = rateLimitSection.Exists()
    ? rateLimitSection.Get<RateLimitingConfiguration>()
    : null;

if (rateLimitConfig is not null)
{
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        AddPolicyIfConfigured(options, "workflow-mutation", rateLimitConfig.WorkflowMutation);
        AddPolicyIfConfigured(options, "task-operation", rateLimitConfig.TaskOperation);
        AddPolicyIfConfigured(options, "read", rateLimitConfig.Read);
        AddPolicyIfConfigured(options, "admin", rateLimitConfig.Admin);
        AddPolicyIfConfigured(options, "polling", rateLimitConfig.Polling);

        options.OnRejected = async (context, token) =>
        {
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfterValue))
                context.HttpContext.Response.Headers.RetryAfter =
                    ((int)retryAfterValue.TotalSeconds).ToString();
            await context.HttpContext.Response.WriteAsJsonAsync(
                new { error = "Too many requests. Please retry later." }, token);
        };
    });
}

static void AddPolicyIfConfigured(RateLimiterOptions options, string policyName, RateLimitPolicy? policy)
{
    if (policy is null) return;
    // Per caller: the token's subject when the request is authenticated (several users behind
    // one proxy or NAT address then don't share a budget), the remote address otherwise.
    options.AddPolicy(policyName, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: RateLimitPartitionKey.For(httpContext),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window = TimeSpan.FromSeconds(policy.Window),
                PermitLimit = policy.PermitLimit,
                QueueLimit = 0
            }));
}

// Adaptive admission limit on the mutation endpoints (Fleans:Admission, on by default, #922):
// an overloaded cluster answers 429 instead of timing out.
builder.Services.AddFleansAdmission(builder.Configuration);

// EF Core persistence — provider selected by Persistence:Provider config key (default: Sqlite)
builder.AddFleansPersistence();

var app = builder.Build();

await app.EnsureDatabaseSchemaAsync();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// gRPC clients don't follow redirects: workers call the URL they are given (in dev, the http
// endpoint, whose dev-cert https sibling they may not trust).
app.UseWhen(
    ctx => ctx.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) != true,
    branch => branch.UseHttpsRedirection());
app.UseExceptionHandler();

// Authentication first, so the rate limiter can partition by the authenticated caller.
if (authEnabled)
    app.UseAuthentication();

if (rateLimitConfig is not null)
    app.UseRateLimiter();

// Always on: controllers carry [Authorize(Policy = ...)] metadata, which endpoint routing refuses
// to run without this middleware. With auth off the policies allow everyone.
app.UseAuthorization();

// After the fixed rate limits and auth: a request they reject never takes an admission slot.
app.UseFleansAdmission();

app.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = true });

app.MapControllers();
// External-task workers: the worker role (or operator/admin); IExternalTaskWorkerAccess then limits
// a worker-only caller to its granted task types (#1168).
app.MapGrpcService<ExternalTaskWorkerGrpcService>().RequireAuthorization(FleansPolicies.RequireWorker);
if (!authEnabled)
    app.Logger.LogWorkerEndpointUnauthenticated();
else if (string.IsNullOrWhiteSpace(builder.Configuration["Authentication:UserIdClaim"]))
    app.Logger.LogUserIdClaimDefault();
if (authEnabled)
    app.Services.GetRequiredService<ProcessAccess>().LogStartup();
// Lifecycle-event subscribers see the user tasks and outcomes of the processes they may view (#1166, #1269).
app.MapGrpcService<WorkflowLifecycleEventsGrpcService>().RequireAuthorization(FleansPolicies.RequireViewerOfProcess);
app.MapDefaultEndpoints();

app.Run();
