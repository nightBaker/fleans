using Fleans.Application.Grains;
using Fleans.Application.QueryModels;

namespace Fleans.Application;

/// <inheritdoc cref="ICompensationLogService"/>
public sealed class CompensationLogService : ICompensationLogService
{
    private readonly IGrainFactory _grainFactory;
    private readonly IWorkflowQueryService _queries;

    public CompensationLogService(IGrainFactory grainFactory, IWorkflowQueryService queries)
    {
        _grainFactory = grainFactory;
        _queries = queries;
    }

    public async Task<IReadOnlyList<CompensationLogEntrySnapshot>> GetCompensationLog(Guid workflowInstanceId, ProcessScope scope)
    {
        if (!await _queries.IsInstanceInScope(workflowInstanceId, scope))
            return [];
        var grain = _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId);
        return await grain.GetCompensationLog();
    }
}
