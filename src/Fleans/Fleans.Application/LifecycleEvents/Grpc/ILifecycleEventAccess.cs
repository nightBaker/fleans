using Grpc.Core;

namespace Fleans.Application.LifecycleEvents.Grpc;

/// <summary>Which processes' lifecycle events a caller may receive (#1269); implemented by the host.</summary>
public interface ILifecycleEventAccess
{
    /// <summary>
    /// The caller's processes. Throws <see cref="RpcException"/> with
    /// <see cref="StatusCode.PermissionDenied"/> when <paramref name="workflowId"/>, the process the
    /// caller asks for, is not one of them.
    /// </summary>
    ProcessScope ScopeFor(ServerCallContext context, string? workflowId);
}
