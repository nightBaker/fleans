using Fleans.Application.QueryModels;

namespace Fleans.Application.Tests;

internal static class QueryServiceTestExtensions
{
    /// <summary>The snapshot without a process scope, for the tests that are not about scopes.</summary>
    public static Task<InstanceStateSnapshot?> GetStateSnapshot(this IWorkflowQueryService queries, Guid workflowInstanceId) =>
        queries.GetStateSnapshot(workflowInstanceId, ProcessScope.All);
}
