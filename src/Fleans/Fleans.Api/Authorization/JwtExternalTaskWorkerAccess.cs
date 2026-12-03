using System.Security.Claims;
using Fleans.Application.ExternalTasks.Grpc;
using Fleans.ServiceDefaults.Authorization;
using Grpc.Core;

namespace Fleans.Api.Authorization;

/// <summary>
/// External-task worker access from the caller's JWT (#1168), registered when
/// <c>Authentication:Authority</c> is set. <c>admin</c> and <c>operator</c> may run every task
/// type; a caller with only the <c>worker</c> role may run the task types listed in
/// <c>Authentication:TaskTypesClaim</c> (default <c>fleans_task_types</c>) — one claim per value
/// (a JSON array) or space-separated values in one claim.
/// <para>
/// Dispatched tasks are bound to the token's subject (<c>sub</c>): the service account of a
/// client-credentials client, shared by all replicas of one worker host, but different for two
/// users signed in through the same client. Without a subject the client id is used. The catalog
/// shows the client id (<c>client_id</c>, <c>azp</c>, <c>appid</c>), which is more readable. A
/// token with neither is refused: its tasks could not be bound to anyone.
/// </para>
/// </summary>
public sealed class JwtExternalTaskWorkerAccess : IExternalTaskWorkerAccess
{
    private static readonly string[] SubjectClaims = ["sub", ClaimTypes.NameIdentifier];
    private static readonly string[] ClientClaims = ["client_id", "azp", "appid"];

    private readonly string _roleClaim;
    private readonly string _taskTypesClaim;

    public JwtExternalTaskWorkerAccess(IConfiguration configuration)
    {
        _roleClaim = FleansAuthorizationExtensions.ResolveRoleClaim(configuration);
        _taskTypesClaim = FleansAuthorizationExtensions.ResolveTaskTypesClaim(configuration);
    }

    public ExternalTaskWorkerCaller Resolve(ServerCallContext context) =>
        Resolve(context.GetHttpContext().User)
        ?? throw new RpcException(new Status(StatusCode.PermissionDenied,
            "The token has no subject (sub) or client id claim, so its tasks cannot be bound to it."));

    /// <summary>The caller, or <c>null</c> when the token names no subject or client.</summary>
    public ExternalTaskWorkerCaller? Resolve(ClaimsPrincipal user)
    {
        var subject = First(user, SubjectClaims);
        var client = First(user, ClientClaims);
        var identity = subject ?? client;
        if (identity is null)
            return null;

        if (FleansAuthorizationExtensions.HasAnyRole(user, _roleClaim, FleansRoles.Admin, FleansRoles.Operator))
            return new ExternalTaskWorkerCaller(identity, grants: null, displayName: client ?? subject);

        var grants = user.FindAll(_taskTypesClaim)
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        return new ExternalTaskWorkerCaller(identity, grants, displayName: client ?? subject);
    }

    private static string? First(ClaimsPrincipal user, string[] types) =>
        types.Select(type => user.FindFirst(type)?.Value).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
