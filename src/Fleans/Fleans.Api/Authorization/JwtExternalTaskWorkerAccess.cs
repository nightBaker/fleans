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
/// (a JSON array) or space-separated values in one claim. The identity that owns dispatched tasks
/// is the token's client: <c>client_id</c>, <c>azp</c>, <c>appid</c>, else <c>sub</c>.
/// </summary>
public sealed class JwtExternalTaskWorkerAccess : IExternalTaskWorkerAccess
{
    private static readonly string[] IdentityClaims = ["client_id", "azp", "appid", "sub", ClaimTypes.NameIdentifier];

    private readonly string _roleClaim;
    private readonly string _taskTypesClaim;

    public JwtExternalTaskWorkerAccess(IConfiguration configuration)
    {
        _roleClaim = FleansAuthorizationExtensions.ResolveRoleClaim(configuration);
        _taskTypesClaim = FleansAuthorizationExtensions.ResolveTaskTypesClaim(configuration);
    }

    public ExternalTaskWorkerCaller Resolve(ServerCallContext context) => Resolve(context.GetHttpContext().User);

    public ExternalTaskWorkerCaller Resolve(ClaimsPrincipal user)
    {
        var identity = IdentityClaims
            .Select(type => user.FindFirst(type)?.Value)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

        if (FleansAuthorizationExtensions.HasAnyRole(user, _roleClaim, FleansRoles.Admin, FleansRoles.Operator))
            return new ExternalTaskWorkerCaller(identity, grants: null);

        var grants = user.FindAll(_taskTypesClaim)
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        return new ExternalTaskWorkerCaller(identity, grants);
    }
}
