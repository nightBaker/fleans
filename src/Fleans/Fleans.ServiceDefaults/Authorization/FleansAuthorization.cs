using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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
        var builder = services.AddAuthorizationBuilder();
        if (!authEnabled)
        {
            builder.AddPolicy(FleansPolicies.RequireAdmin, AllowAll);
            builder.AddPolicy(FleansPolicies.RequireOperator, AllowAll);
            builder.AddPolicy(FleansPolicies.RequireUser, AllowAll);
            builder.AddPolicy(FleansPolicies.RequireDeploy, AllowAll);
            builder.AddPolicy(FleansPolicies.RequireDebug, AllowAll);
            builder.AddPolicy(FleansPolicies.RequireWorker, AllowAll);
            builder.AddPolicy(FleansPolicies.RequireStart, AllowAll);
            builder.AddPolicy(FleansPolicies.RequireViewer, AllowAll);
            return builder;
        }

        var roleClaim = ResolveRoleClaim(configuration);
        builder.AddPolicy(FleansPolicies.RequireAdmin, Require(roleClaim, FleansRoles.Admin));
        builder.AddPolicy(FleansPolicies.RequireOperator, Require(roleClaim, FleansRoles.Admin, FleansRoles.Operator));
        builder.AddPolicy(FleansPolicies.RequireUser, Require(roleClaim, FleansRoles.Admin, FleansRoles.Operator, FleansRoles.User));
        builder.AddPolicy(FleansPolicies.RequireDeploy, Require(roleClaim, FleansRoles.Admin, FleansRoles.Deployer));
        builder.AddPolicy(FleansPolicies.RequireDebug, Require(roleClaim, FleansRoles.Admin, FleansRoles.Debugger));
        builder.AddPolicy(FleansPolicies.RequireWorker, Require(roleClaim, FleansRoles.Admin, FleansRoles.Operator, FleansRoles.Worker));
        builder.AddPolicy(FleansPolicies.RequireStart, Require(roleClaim, FleansRoles.Admin, FleansRoles.Operator, FleansRoles.Starter));
        builder.AddPolicy(FleansPolicies.RequireViewer, Require(roleClaim, FleansRoles.Admin, FleansRoles.Operator, FleansRoles.Viewer));
        return builder;
    }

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
}
