using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Fleans.ServiceDefaults.Authorization;

/// <summary>
/// The Fleans roles (#720), as they appear in the caller's role claim. <see cref="Admin"/> ⊇
/// <see cref="Operator"/> ⊇ <see cref="User"/> is a hierarchy; <see cref="Deployer"/>,
/// <see cref="Debugger"/>, <see cref="Worker"/>, <see cref="Starter"/> and <see cref="Viewer"/> each grant
/// one capability on their own; <see cref="Admin"/> includes all of them, <see cref="Operator"/> the last three.
/// </summary>
public static class FleansRoles
{
    /// <summary>Deploys, disables, migrates and purges; approves deploy requests; edits settings.</summary>
    public const string Admin = "admin";

    /// <summary>Starts and inspects instances, sends messages/signals, runs external-task workers of any task type.</summary>
    public const string Operator = "operator";

    /// <summary>
    /// Runs external-task workers (the gRPC worker service) and nothing else, limited to the task
    /// types in the caller's <c>Authentication:TaskTypesClaim</c> (#1168).
    /// </summary>
    public const string Worker = "worker";

    /// <summary>
    /// Starts instances and sends messages/signals, and nothing else (#1268): for integrations that
    /// hand work to a process. Not limited by process: it may start or message any of them.
    /// </summary>
    public const string Starter = "starter";

    /// <summary>
    /// Reads definitions, instances (variables included), deploy requests and lifecycle events, and
    /// changes nothing (#1267): for dashboards, auditors and monitoring. Not limited by process.
    /// </summary>
    public const string Viewer = "viewer";

    /// <summary>Tasklist only: lists, claims and completes user tasks.</summary>
    public const string User = "user";

    /// <summary>Deploys definitions (directly or by submitting a deploy request) and opens the editor.</summary>
    public const string Deployer = "deployer";

    /// <summary>Uses the Admin UI instance debugger (journal step-through). Combine with <see cref="Viewer"/> or <see cref="Operator"/>.</summary>
    public const string Debugger = "debugger";
}

/// <summary>Authorization policy names applied to API endpoints and Admin UI pages.</summary>
public static class FleansPolicies
{
    public const string RequireAdmin = nameof(RequireAdmin);
    public const string RequireOperator = nameof(RequireOperator);
    public const string RequireUser = nameof(RequireUser);
    public const string RequireDeploy = nameof(RequireDeploy);
    public const string RequireDebug = nameof(RequireDebug);
    public const string RequireWorker = nameof(RequireWorker);
    public const string RequireStart = nameof(RequireStart);
    public const string RequireViewer = nameof(RequireViewer);

    // Also pass for a caller holding the role for some processes only (#1269). An endpoint that
    // names one must check the process against ProcessAccess.ScopeOf; the policies above keep
    // requiring the global role.
    public const string RequireAdminOfProcess = nameof(RequireAdminOfProcess);
    public const string RequireOperatorOfProcess = nameof(RequireOperatorOfProcess);
    public const string RequireUserOfProcess = nameof(RequireUserOfProcess);
    public const string RequireDeployOfProcess = nameof(RequireDeployOfProcess);
    public const string RequireDebugOfProcess = nameof(RequireDebugOfProcess);
    public const string RequireStartOfProcess = nameof(RequireStartOfProcess);
    public const string RequireViewerOfProcess = nameof(RequireViewerOfProcess);
}

public static class FleansAuthorizationExtensions
{
    /// <summary>Default role claim; override with <c>Authentication:RoleClaim</c>.</summary>
    public const string DefaultRoleClaim = "roles";

    /// <summary>Default task-type grant claim of the <c>worker</c> role; override with <c>Authentication:TaskTypesClaim</c>.</summary>
    public const string DefaultTaskTypesClaim = "fleans_task_types";

    /// <summary>
    /// Registers the <see cref="FleansPolicies"/>. With <paramref name="authEnabled"/> each policy
    /// requires an authenticated caller holding the role or one above it, read from the
    /// <c>Authentication:RoleClaim</c> claim. With auth disabled every policy allows everyone, so
    /// the dev-mode behaviour (no identity at all) stays unchanged.
    /// </summary>
    public static AuthorizationBuilder AddFleansRolePolicies(
        this IServiceCollection services, IConfiguration configuration, bool authEnabled)
    {
        services.AddSingleton(sp => new ProcessAccess(
            configuration, authEnabled, sp.GetRequiredService<ILogger<ProcessAccess>>()));

        var builder = services.AddAuthorizationBuilder();
        var roleClaim = ResolveRoleClaim(configuration);
        foreach (var (policy, roles) in PolicyRoles)
            builder.AddPolicy(policy, authEnabled ? Require(roleClaim, roles) : AllowAll);

        services.AddOptions<AuthorizationOptions>().Configure<ProcessAccess>((options, access) =>
        {
            foreach (var (processPolicy, policy) in ProcessPolicies)
                options.AddPolicy(processPolicy, authEnabled ? RequireOfProcess(access, policy) : AllowAll);
        });
        return builder;
    }

    /// <summary>The roles that satisfy each policy, the one table behind the policies and <see cref="ProcessAccess"/>.</summary>
    private static readonly Dictionary<string, string[]> PolicyRoles = new()
    {
        [FleansPolicies.RequireAdmin] = [FleansRoles.Admin],
        [FleansPolicies.RequireOperator] = [FleansRoles.Admin, FleansRoles.Operator],
        [FleansPolicies.RequireUser] = [FleansRoles.Admin, FleansRoles.Operator, FleansRoles.User],
        [FleansPolicies.RequireDeploy] = [FleansRoles.Admin, FleansRoles.Deployer],
        [FleansPolicies.RequireDebug] = [FleansRoles.Admin, FleansRoles.Debugger],
        [FleansPolicies.RequireWorker] = [FleansRoles.Admin, FleansRoles.Operator, FleansRoles.Worker],
        [FleansPolicies.RequireStart] = [FleansRoles.Admin, FleansRoles.Operator, FleansRoles.Starter],
        [FleansPolicies.RequireViewer] = [FleansRoles.Admin, FleansRoles.Operator, FleansRoles.Viewer],
    };

    // Process variant → the policy it widens. No RequireWorker: tasks of one type come from every
    // process, so a process role must not open the worker service.
    private static readonly Dictionary<string, string> ProcessPolicies = new()
    {
        [FleansPolicies.RequireAdminOfProcess] = FleansPolicies.RequireAdmin,
        [FleansPolicies.RequireOperatorOfProcess] = FleansPolicies.RequireOperator,
        [FleansPolicies.RequireUserOfProcess] = FleansPolicies.RequireUser,
        [FleansPolicies.RequireDeployOfProcess] = FleansPolicies.RequireDeploy,
        [FleansPolicies.RequireDebugOfProcess] = FleansPolicies.RequireDebug,
        [FleansPolicies.RequireStartOfProcess] = FleansPolicies.RequireStart,
        [FleansPolicies.RequireViewerOfProcess] = FleansPolicies.RequireViewer,
    };

    internal static string[] RolesOf(string policy) => PolicyRoles[policy];

    internal static bool HasProcessVariant(string policy) => ProcessPolicies.ContainsValue(policy);

    /// <summary>
    /// The role claim name: <c>Authentication:RoleClaim</c>, or <see cref="DefaultRoleClaim"/> when blank.
    /// The one place that reads it, so the policies and the Admin UI's OIDC claim mapping agree.
    /// </summary>
    public static string ResolveRoleClaim(IConfiguration configuration)
    {
        var roleClaim = configuration["Authentication:RoleClaim"];
        return string.IsNullOrWhiteSpace(roleClaim) ? DefaultRoleClaim : roleClaim;
    }

    /// <summary>
    /// The task-type grant claim: <c>Authentication:TaskTypesClaim</c>, or <see cref="DefaultTaskTypesClaim"/> when blank.
    /// </summary>
    public static string ResolveTaskTypesClaim(IConfiguration configuration)
    {
        var claim = configuration["Authentication:TaskTypesClaim"];
        return string.IsNullOrWhiteSpace(claim) ? DefaultTaskTypesClaim : claim;
    }

    /// <summary>
    /// True when <paramref name="user"/> carries any of <paramref name="roles"/> in
    /// <paramref name="roleClaim"/>. Role values compare ordinally (case-sensitive), like group names.
    /// </summary>
    public static bool HasAnyRole(ClaimsPrincipal user, string roleClaim, params string[] roles)
    {
        // The JWT bearer and OIDC handlers' default inbound claim mapping renames `roles` / `role`
        // to ClaimTypes.Role, so accept that type too for those names (same idea as the `sub`
        // fallback in JwtUserIdResolver).
        var acceptMapped = roleClaim is "roles" or "role";
        return user.Claims.Any(c =>
            (c.Type == roleClaim || (acceptMapped && c.Type == ClaimTypes.Role))
            && roles.Contains(c.Value, StringComparer.Ordinal));
    }

    /// <summary>The caller's client id, or its subject when the token names no client; <c>null</c> for neither.</summary>
    public static string? ClientOf(ClaimsPrincipal user) =>
        FirstClaim(user, "client_id", "azp", "appid") ?? SubjectOf(user);

    /// <summary>The caller's subject (<c>sub</c>), or <c>null</c>.</summary>
    public static string? SubjectOf(ClaimsPrincipal user) => FirstClaim(user, "sub", ClaimTypes.NameIdentifier);

    private static string? FirstClaim(ClaimsPrincipal user, params string[] types) =>
        types.Select(type => user.FindFirst(type)?.Value).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    /// <summary>Opt-out of <see cref="EnsureAuthenticationOrOptOut"/>: run without authentication on purpose.</summary>
    public const string AllowAnonymousKey = "Authentication:AllowAnonymous";

    /// <summary>
    /// Refuses to start a host that has no authentication outside <c>Development</c> (#1176): with
    /// auth off every policy allows everyone, so a forgotten <c>Authentication:Authority</c> would
    /// leave deploy, start and every instance's variables open. <c>Authentication:AllowAnonymous=true</c>
    /// opts out explicitly. Returns <c>true</c> when the host runs anonymously, so the caller logs it.
    /// </summary>
    /// <param name="host">The host's name in the error, e.g. <c>Fleans.Api</c>.</param>
    /// <param name="required">What turns authentication on for this host, for the error message.</param>
    public static bool EnsureAuthenticationOrOptOut(
        IConfiguration configuration, IHostEnvironment environment, bool authEnabled, string host,
        string required = "Authentication:Authority")
    {
        if (authEnabled)
            return false;
        if (!environment.IsDevelopment() && !string.Equals(configuration[AllowAnonymousKey], "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{host} has no authentication configured: set {required}, or set {AllowAnonymousKey}=true " +
                "to run without authentication on purpose (anyone who reaches it can then deploy and run " +
                "processes and read their data).");
        }
        return true;
    }

    /// <summary>
    /// The claim type the default inbound claim mapping of JwtBearer / OpenIdConnect gives a
    /// short JWT claim name, for the names operators use as a user id; <c>null</c> for others.
    /// </summary>
    public static string? MappedClaimType(string claimName) => claimName switch
    {
        "sub" => ClaimTypes.NameIdentifier,
        "oid" => "http://schemas.microsoft.com/identity/claims/objectidentifier",
        _ => null,
    };

    private static void AllowAll(AuthorizationPolicyBuilder policy) => policy.RequireAssertion(_ => true);

    private static Action<AuthorizationPolicyBuilder> Require(string roleClaim, params string[] roles) =>
        policy => policy
            .RequireAuthenticatedUser()
            .RequireAssertion(ctx => HasAnyRole(ctx.User, roleClaim, roles));

    private static Action<AuthorizationPolicyBuilder> RequireOfProcess(ProcessAccess access, string policy) =>
        builder => builder
            .RequireAuthenticatedUser()
            .RequireAssertion(ctx => !access.ScopeOf(ctx.User, policy).IsNone);
}
