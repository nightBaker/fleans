using Fleans.Application;
using Fleans.Application.LifecycleEvents.Grpc;
using Fleans.ServiceDefaults.Authorization;
using Grpc.Core;

namespace Fleans.Api.Authorization;

/// <summary>Lifecycle events are limited to the processes the caller may view (#1269).</summary>
public sealed class LifecycleEventAccess(ProcessAccess access) : ILifecycleEventAccess
{
    public ProcessScope ScopeFor(ServerCallContext context, string? workflowId)
    {
        var user = context.GetHttpContext().User;
        var scope = access.ScopeOf(user, FleansPolicies.RequireViewer);
        if (workflowId is not null && !scope.Contains(workflowId))
        {
            access.LogRefused(user, "Subscribe", workflowId);
            throw new RpcException(new Status(StatusCode.PermissionDenied, $"The caller has no role for process '{workflowId}'."));
        }
        return scope;
    }
}
