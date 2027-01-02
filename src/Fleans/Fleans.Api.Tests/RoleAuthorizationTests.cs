using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Fleans.Api.Authorization;
using Fleans.Api.Controllers;
using Fleans.Application;
using Fleans.Application.Bpmn;
using Fleans.Application.ExternalTasks;
using Fleans.Application.ExternalTasks.Grpc;
using Fleans.Application.InstanceMigration;
using Fleans.Application.LifecycleEvents;
using Fleans.Application.LifecycleEvents.Grpc;
using Fleans.ServiceDefaults.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using Orleans;

namespace Fleans.Api.Tests;

/// <summary>
/// The role-to-endpoint matrix (#720) through the real HTTP pipeline: JWT bearer validation of
/// self-issued tokens, the controllers' <c>[Authorize(Policy = ...)]</c> attributes and the policies
/// registered by <see cref="ApiAuthorizationExtensions"/>, wired as <c>Program.cs</c> wires them.
/// Services behind the controllers are substitutes; the tests assert only who gets past
/// authorization (403/401 vs anything else).
/// </summary>
[TestClass]
public class RoleAuthorizationTests
{
    private const string Issuer = "https://idp.test/realms/fleans";
    private const string Audience = "fleans-api";
    private static readonly SymmetricSecurityKey SigningKey = new(Encoding.UTF8.GetBytes("fleans-rbac-test-signing-key-32bytes!!"));
    private static readonly Guid Id = Guid.NewGuid();

    private const string GrpcCompleteTask = "/fleans.externaltasks.v1.ExternalTaskWorker/CompleteTask";

    private const string GrpcLifecycleSubscribe = "/fleans.lifecycle.v1.WorkflowLifecycleEvents/Subscribe";

    // Who may call an endpoint. admin ⊇ operator ⊇ user; deployer and debugger stand alone.
    private static readonly string[] UserUp = [FleansRoles.User, FleansRoles.Operator, FleansRoles.Admin];
    private static readonly string[] OperatorUp = [FleansRoles.Operator, FleansRoles.Admin];
    private static readonly string[] AdminOnly = [FleansRoles.Admin];
    private static readonly string[] Deploy = [FleansRoles.Deployer, FleansRoles.Admin];
    private static readonly string[] WorkerUp = [FleansRoles.Worker, FleansRoles.Operator, FleansRoles.Admin];

    private static readonly string[] StarterUp = [FleansRoles.Starter, FleansRoles.Operator, FleansRoles.Admin];
    private static readonly string[] ViewerUp = [FleansRoles.Viewer, FleansRoles.Operator, FleansRoles.Admin];

    private static readonly string[] AllRoles =
        [FleansRoles.User, FleansRoles.Operator, FleansRoles.Admin, FleansRoles.Deployer, FleansRoles.Debugger, FleansRoles.Worker, FleansRoles.Starter, FleansRoles.Viewer];

    /// <summary>What an endpoint does with a role granted for some processes only (#1269).</summary>
    private enum ProcessRoles
    {
        /// <summary>Refuses it: the endpoint needs the global role.</summary>
        None,
        /// <summary>The request names process <c>k</c>: <c>403</c> unless the role covers it.</summary>
        ByKey,
        /// <summary>Names an id or nothing: lets the role in, and shows only its processes.</summary>
        Filtered,
    }

    /// <summary>Every API endpoint and the roles that may call it.</summary>
    private static readonly (string Method, string Path, string[] Allowed, ProcessRoles Process)[] Matrix =
    [
        // Tasklist — user and above.
        ("GET", "/UserTasks", UserUp, ProcessRoles.Filtered),
        ("GET", $"/UserTasks/{Id}", UserUp, ProcessRoles.Filtered),
        ("POST", $"/UserTasks/{Id}/claim", UserUp, ProcessRoles.Filtered),
        ("POST", $"/UserTasks/{Id}/unclaim", UserUp, ProcessRoles.Filtered),
        ("POST", $"/UserTasks/{Id}/complete", UserUp, ProcessRoles.Filtered),
        ("POST", $"/UserTasks/{Id}/fail", UserUp, ProcessRoles.Filtered),
        ("POST", $"/UserTasks/{Id}/cancel", OperatorUp, ProcessRoles.Filtered),

        // Starting work (#1268) — starter, operator or admin; nothing else is open to starter.
        ("POST", "/Execution/start", StarterUp, ProcessRoles.None),
        ("POST", "/Execution/message", StarterUp, ProcessRoles.None),
        ("POST", "/Execution/signal", StarterUp, ProcessRoles.None),

        // Instance lifecycle — operator and above.
        ("POST", "/Execution/evaluate-conditions", OperatorUp, ProcessRoles.None),
        ("POST", "/Execution/complete-activity", OperatorUp, ProcessRoles.None),
        ("POST", "/Execution/fail-activity", OperatorUp, ProcessRoles.None),

        // Read access (#1267) — viewer, operator or admin; nothing else is open to viewer.
        ("GET", $"/Execution/{Id}/activities/{Id}/variables", ViewerUp, ProcessRoles.Filtered),
        ("GET", $"/Instances/{Id}/state", ViewerUp, ProcessRoles.Filtered),
        ("GET", "/Definitions", ViewerUp, ProcessRoles.Filtered),
        ("GET", "/Definitions/latest?keys=k", ViewerUp, ProcessRoles.ByKey),
        ("GET", "/Definitions/k/instances", ViewerUp, ProcessRoles.ByKey),
        ("GET", "/Definitions/k/1/instances", ViewerUp, ProcessRoles.ByKey),
        ("GET", "/Definitions/k/versions/1/migration-preview", ViewerUp, ProcessRoles.ByKey),
        ("GET", "/custom-tasks", ViewerUp, ProcessRoles.None),
        ("GET", "/custom-tasks/t", ViewerUp, ProcessRoles.None),
        ("GET", "/Deployments/requests", ViewerUp, ProcessRoles.Filtered),
        ("GET", $"/Deployments/requests/{Id}", ViewerUp, ProcessRoles.Filtered),
        ("GET", $"/Deployments/requests/{Id}/bpmn", ViewerUp, ProcessRoles.Filtered),

        ("GRPC", GrpcLifecycleSubscribe, ViewerUp, ProcessRoles.Filtered),

        // External-task workers (#1168) — worker, operator or admin; nothing else is open to worker.
        ("GRPC", GrpcCompleteTask, WorkerUp, ProcessRoles.None),

        // Deploy — deployer or admin; the rest of definition and cluster management — admin only.
        ("POST", "/Definitions/deploy", Deploy, ProcessRoles.None),
        ("POST", "/Definitions/disable", AdminOnly, ProcessRoles.None),
        ("POST", "/Definitions/enable", AdminOnly, ProcessRoles.None),
        ("POST", "/Instances/purge", AdminOnly, ProcessRoles.None),
        ("POST", $"/Instances/{Id}/migrate", AdminOnly, ProcessRoles.None),
        ("POST", "/Instances/migrate", AdminOnly, ProcessRoles.None),
        ("PUT", "/custom-tasks/t/allowed-processes", AdminOnly, ProcessRoles.None),
        // Submitting deploys at once when no approvals are required, so it is a deploy.
        ("POST", "/Deployments/requests", Deploy, ProcessRoles.None),
        ("POST", $"/Deployments/requests/{Id}/withdraw", Deploy, ProcessRoles.None),
        ("POST", $"/Deployments/requests/{Id}/approve", AdminOnly, ProcessRoles.None),
        ("POST", $"/Deployments/requests/{Id}/reject", AdminOnly, ProcessRoles.None),
        ("POST", $"/Deployments/requests/{Id}/retry", AdminOnly, ProcessRoles.None),
    ];

    private WebApplication? _app;

    [TestCleanup]
    public async Task Cleanup()
    {
        if (_app is not null)
            await _app.DisposeAsync();
    }

    [TestMethod]
    [DataRow(FleansRoles.User)]
    [DataRow(FleansRoles.Operator)]
    [DataRow(FleansRoles.Admin)]
    [DataRow(FleansRoles.Deployer)]
    [DataRow(FleansRoles.Debugger)]
    [DataRow(FleansRoles.Worker)]
    [DataRow(FleansRoles.Starter)]
    [DataRow(FleansRoles.Viewer)]
    public async Task EachRole_Gets403OutOfRole_AndPassesInRole(string role)
    {
        // Arrange
        var client = await StartAsync(authEnabled: true);
        var token = Token(("roles", role));
        var failures = new List<string>();

        // Act
        foreach (var (method, path, allowedRoles, _) in Matrix)
        {
            using var response = await SendAsync(client, method, path, token);
            var allowed = allowedRoles.Contains(role);
            var forbidden = response.StatusCode == HttpStatusCode.Forbidden;
            if (response.StatusCode == HttpStatusCode.Unauthorized || allowed == forbidden)
                failures.Add($"{method} {path} as {role}: {(int)response.StatusCode} (expected {(allowed ? "allowed" : "403")})");
        }

        // Assert
        Assert.IsEmpty(failures, string.Join(Environment.NewLine, failures));
    }

    [TestMethod]
    [DataRow(FleansRoles.Admin)]
    [DataRow(FleansRoles.Operator)]
    [DataRow(FleansRoles.Viewer)]
    [DataRow(FleansRoles.Starter)]
    [DataRow(FleansRoles.Deployer)]
    [DataRow(FleansRoles.Debugger)]
    public async Task EachProcessRole_OpensOnlyTheEndpointsThatCheckTheProcess(string role)
    {
        // Arrange — one grant that covers process `k` of the paths, one that does not
        var client = await StartAsync(authEnabled: true, processRoles: true);
        var failures = new List<string>();

        // Act
        foreach (var (grant, coversKey) in new[] { ($"{role}:k", true), ($"{role}:K*", false) })
        {
            var token = Token((ProcessAccess.DefaultClaim, grant));
            foreach (var (method, path, allowedRoles, process) in Matrix)
            {
                using var response = await SendAsync(client, method, path, token);
                var allowed = process != ProcessRoles.None && allowedRoles.Contains(role)
                    && (coversKey || process != ProcessRoles.ByKey);
                var forbidden = response.StatusCode == HttpStatusCode.Forbidden;
                if (response.StatusCode == HttpStatusCode.Unauthorized || allowed == forbidden)
                    failures.Add($"{method} {path} as {grant}: {(int)response.StatusCode} (expected {(allowed ? "allowed" : "403")})");
            }
        }

        // Assert
        Assert.IsEmpty(failures, string.Join(Environment.NewLine, failures));
    }

    [TestMethod]
    public async Task ProcessRolesOff_GrantNothing()
    {
        // Arrange
        var client = await StartAsync(authEnabled: true);
        var token = Token((ProcessAccess.DefaultClaim, "admin:*"));

        // Act + Assert
        foreach (var (method, path, _, _) in Matrix)
        {
            using var response = await SendAsync(client, method, path, token);
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, $"{method} {path}");
        }
    }

    [TestMethod]
    public async Task Subscribe_ToAProcessOutsideTheGrants_IsPermissionDenied()
    {
        // Arrange — workflow_id = "k"
        var client = await StartAsync(authEnabled: true, processRoles: true);
        using var request = new HttpRequestMessage(HttpMethod.Post, GrpcLifecycleSubscribe)
        {
            Content = new ByteArrayContent([0, 0, 0, 0, 3, 0x1A, 1, (byte)'k']) { Headers = { ContentType = new MediaTypeHeaderValue("application/grpc-web") } },
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token((ProcessAccess.DefaultClaim, "viewer:other")));

        // Act
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        // Assert — PermissionDenied is 7; a refusal before the first message may come in headers or trailers
        var status = response.Headers.TryGetValues("grpc-status", out var values) ? values.Single() : body;
        StringAssert.Contains(status, "7");
        Assert.DoesNotContain("grpc-status: 0", body);
    }

    [TestMethod]
    public async Task DeployerPlusOperator_GetsTheUnionOfBoth()
    {
        // Arrange — capability roles add to the hierarchy rather than replace it.
        var client = await StartAsync(authEnabled: true);
        var token = Token(("roles", FleansRoles.Operator), ("roles", FleansRoles.Deployer));

        // Act + Assert
        foreach (var (method, path, allowedRoles, _) in Matrix)
        {
            using var response = await SendAsync(client, method, path, token);
            var allowed = allowedRoles.Contains(FleansRoles.Operator) || allowedRoles.Contains(FleansRoles.Deployer);
            Assert.AreEqual(!allowed, response.StatusCode == HttpStatusCode.Forbidden, $"{method} {path}: {(int)response.StatusCode}");
        }
    }

    [TestMethod]
    public void EveryMatrixRole_IsAKnownRole()
    {
        Assert.IsTrue(Matrix.SelectMany(m => m.Allowed).All(AllRoles.Contains));
    }

    [TestMethod]
    public async Task AuthenticatedWithoutAnyRole_Gets403Everywhere()
    {
        // Arrange
        var client = await StartAsync(authEnabled: true);
        var token = Token(("roles", "guest"), ("groups", "managers"));

        // Act + Assert
        foreach (var (method, path, _, _) in Matrix)
        {
            using var response = await SendAsync(client, method, path, token);
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, $"{method} {path}");
        }
    }

    [TestMethod]
    public async Task Anonymous_Gets401Everywhere()
    {
        // Arrange
        var client = await StartAsync(authEnabled: true);

        // Act + Assert
        foreach (var (method, path, _, _) in Matrix)
        {
            using var response = await SendAsync(client, method, path, token: null);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, $"{method} {path}");
        }
    }

    [TestMethod]
    public async Task ConfiguredRoleClaim_IsTheOneRead()
    {
        // Arrange — roles under a custom claim name; the default `roles` claim is ignored.
        var client = await StartAsync(authEnabled: true, roleClaim: "fleans_roles");

        // Act
        using var custom = await SendAsync(client, "POST", "/Definitions/disable", Token(("fleans_roles", FleansRoles.Admin)));
        using var defaultName = await SendAsync(client, "POST", "/Definitions/disable", Token(("roles", FleansRoles.Admin)));

        // Assert
        Assert.AreNotEqual(HttpStatusCode.Forbidden, custom.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, defaultName.StatusCode);
    }

    [TestMethod]
    public async Task RoleValues_AreCaseSensitive()
    {
        // Arrange
        var client = await StartAsync(authEnabled: true);

        // Act
        using var response = await SendAsync(client, "POST", "/Definitions/disable", Token(("roles", "Admin")));

        // Assert
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AuthDisabled_AnonymousReachesEveryEndpoint()
    {
        // Arrange
        var client = await StartAsync(authEnabled: false);

        // Act + Assert
        foreach (var (method, path, _, _) in Matrix)
        {
            using var response = await SendAsync(client, method, path, token: null);
            Assert.IsFalse(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                $"{method} {path}: {(int)response.StatusCode}");
        }
    }

    [TestMethod]
    public async Task EveryControllerAction_NamesARolePolicy()
    {
        // Arrange — guards against a new endpoint shipping with only the authenticated fallback.
        await StartAsync(authEnabled: true);
        var actions = _app!.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Where(e => e.Metadata.GetMetadata<ControllerActionDescriptor>() is not null)
            .ToList();

        // Act
        var unclassified = actions
            .Where(e => !e.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy is not null))
            .Select(e => e.DisplayName)
            .ToList();

        // Assert
        Assert.IsNotEmpty(actions);
        Assert.IsEmpty(unclassified, string.Join(Environment.NewLine, unclassified));
        Assert.HasCount(actions.Count, Matrix.Where(m => m.Method != "GRPC").ToList(),
            "every controller action must have a row in the matrix (and the docs' role matrix)");
    }

    private async Task<HttpClient> StartAsync(bool authEnabled, string? roleClaim = null, bool processRoles = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:RoleClaim"] = roleClaim,
            [ProcessAccess.EnabledKey] = processRoles.ToString(),
        });

        if (authEnabled)
        {
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(o => o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = Issuer,
                    ValidAudience = Audience,
                    IssuerSigningKey = SigningKey,
                });
            builder.Services.AddSingleton<IUserGroupResolver, JwtUserGroupResolver>();
            builder.Services.AddSingleton<IUserIdResolver, JwtUserIdResolver>();
            builder.Services.AddSingleton<IExternalTaskWorkerAccess, JwtExternalTaskWorkerAccess>();
        }
        else
        {
            builder.Services.AddSingleton<IUserGroupResolver, BodyUserGroupResolver>();
            builder.Services.AddSingleton<IUserIdResolver, BodyUserIdResolver>();
            builder.Services.AddSingleton<IExternalTaskWorkerAccess, AllowAnyExternalTaskWorker>();
        }
        builder.Services.AddFleansApiAuthorization(builder.Configuration, authEnabled);

        builder.Services.AddControllers().AddApplicationPart(typeof(ExecutionController).Assembly);
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(Substitute.For<IWorkflowCommandService>());
        builder.Services.AddSingleton(Substitute.For<IWorkflowQueryService>());
        builder.Services.AddSingleton(Substitute.For<IBpmnConverter>());
        builder.Services.AddSingleton(Substitute.For<IInstanceMigrationService>());
        builder.Services.AddSingleton(Substitute.For<IWorkflowInstancePurgeService>());
        builder.Services.AddSingleton(Substitute.For<IGrainFactory>());
        builder.Services.AddSingleton(new ExternalTaskWorkerConnections());
        builder.Services.AddOptions<ExternalTaskOptions>();
        builder.Services.AddOptions<LifecycleEventOptions>();
        builder.Services.AddSingleton(TimeProvider.System);

        _app = builder.Build();
        // Substitutes return null/default, so authorized calls may throw — report those as 500
        // instead of letting TestServer rethrow them.
        _app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch when (!ctx.Response.HasStarted) { ctx.Response.StatusCode = StatusCodes.Status500InternalServerError; }
        });
        if (authEnabled)
            _app.UseAuthentication();
        _app.UseAuthorization();
        _app.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = true });
        _app.MapControllers();
        _app.MapGrpcService<ExternalTaskWorkerGrpcService>().RequireAuthorization(FleansPolicies.RequireWorker);
        _app.MapGrpcService<WorkflowLifecycleEventsGrpcService>().RequireAuthorization(FleansPolicies.RequireViewerOfProcess);
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static string Token(params (string Type, string Value)[] claims)
    {
        var identity = new ClaimsIdentity([new Claim("preferred_username", "tester"), .. claims.Select(c => new Claim(c.Type, c.Value))]);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Subject = identity,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path, string? token)
    {
        var request = method == "GRPC"
            ? new HttpRequestMessage(HttpMethod.Post, path)
            {
                // Field 2 = [0]: an unspecified event type, so an authorized Subscribe is refused at once
                // instead of holding its stream open.
                Content = new ByteArrayContent([0, 0, 0, 0, 3, 0x12, 1, 0]) { Headers = { ContentType = new MediaTypeHeaderValue("application/grpc-web") } },
            }
            : new HttpRequestMessage(new HttpMethod(method), path)
            {
                Content = method == "GET" ? null : new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }
}
