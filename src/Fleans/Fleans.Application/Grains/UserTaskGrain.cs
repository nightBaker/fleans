using Fleans.Application.Placement;
using Fleans.Domain;
using Fleans.Domain.States;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Fleans.Application.Grains;

[CorePlacement]
public partial class UserTaskGrain : Grain, IUserTaskGrain
{
    private readonly ILogger<UserTaskGrain> _logger;
    private readonly IPersistentState<UserTaskState> _state;

    public UserTaskGrain(
        ILogger<UserTaskGrain> logger,
        [PersistentState("state", GrainStorageNames.UserTasks)]
        IPersistentState<UserTaskState> state)
    {
        _logger = logger;
        _state = state;
    }

    public async Task Register(Guid workflowInstanceId, string processDefinitionKey, string activityId,
        string? assignee, IReadOnlyList<string> candidateGroups,
        IReadOnlyList<string> candidateUsers, IReadOnlyList<string>? expectedOutputVariables)
    {
        // A retried registration must not reset a task that was already persisted,
        // possibly claimed or completed while the caller waited for the first reply (#851).
        if (_state.RecordExists)
            return;

        var activityInstanceId = this.GetPrimaryKey();
        _state.State.ActivityInstanceId = activityInstanceId;
        _state.State.WorkflowInstanceId = workflowInstanceId;
        _state.State.ProcessDefinitionKey = processDefinitionKey;
        _state.State.ActivityId = activityId;
        _state.State.Assignee = assignee;
        _state.State.CandidateGroups = candidateGroups;
        _state.State.CandidateUsers = candidateUsers;
        _state.State.ExpectedOutputVariables = expectedOutputVariables;
        _state.State.TaskState = UserTaskLifecycleState.Created;
        _state.State.CreatedAt = DateTimeOffset.UtcNow;

        try
        {
            await _state.WriteStateAsync();
        }
        catch
        {
            // The write may have committed before throwing, leaving RecordExists/ETag stale.
            // Resync with storage so the caller's retry hits the guard above instead of an
            // ETag mismatch (#851).
            await _state.ReadStateAsync();
            throw;
        }
        LogUserTaskRegistered(activityInstanceId, activityId, workflowInstanceId);
    }

    public async Task Discard()
    {
        await _state.ClearStateAsync();
        LogUserTaskDiscarded(this.GetPrimaryKey());
    }

    public async Task Redefine(string activityId, string? assignee, IReadOnlyList<string> candidateGroups,
        IReadOnlyList<string> candidateUsers, IReadOnlyList<string>? expectedOutputVariables)
    {
        // Nothing to update when registration never landed: the task is not listed anyway.
        if (!_state.RecordExists)
            return;

        _state.State.ActivityId = activityId;
        _state.State.Assignee = assignee;
        _state.State.CandidateGroups = candidateGroups.ToList();
        _state.State.CandidateUsers = candidateUsers.ToList();
        _state.State.ExpectedOutputVariables = expectedOutputVariables?.ToList();

        await _state.WriteStateAsync();
        LogUserTaskRedefined(this.GetPrimaryKey(), activityId);
    }

    public async Task UpdateClaim(string? claimedBy, UserTaskLifecycleState taskState)
    {
        var activityInstanceId = this.GetPrimaryKey();
        _state.State.ClaimedBy = claimedBy;
        _state.State.ClaimedAt = claimedBy is not null ? DateTimeOffset.UtcNow : null;
        _state.State.TaskState = taskState;

        await _state.WriteStateAsync();
        LogUserTaskClaimUpdated(activityInstanceId, claimedBy, taskState);
    }

    public async Task MarkCompleted(UserTaskLifecycleState finalState = UserTaskLifecycleState.Completed)
    {
        var activityInstanceId = this.GetPrimaryKey();
        _state.State.TaskState = finalState;

        await _state.WriteStateAsync();
        LogUserTaskCompleted(activityInstanceId);
    }

    public Task<UserTaskState?> GetState()
    {
        if (!_state.RecordExists)
            return Task.FromResult<UserTaskState?>(null);

        return Task.FromResult<UserTaskState?>(_state.State);
    }

    [LoggerMessage(EventId = 4100, Level = LogLevel.Information,
        Message = "User task registered: ActivityInstanceId={ActivityInstanceId}, ActivityId={ActivityId}, WorkflowInstanceId={WorkflowInstanceId}")]
    private partial void LogUserTaskRegistered(Guid activityInstanceId, string activityId, Guid workflowInstanceId);

    [LoggerMessage(EventId = 4101, Level = LogLevel.Information,
        Message = "User task claim updated: ActivityInstanceId={ActivityInstanceId}, ClaimedBy={ClaimedBy}, TaskState={TaskState}")]
    private partial void LogUserTaskClaimUpdated(Guid activityInstanceId, string? claimedBy, UserTaskLifecycleState taskState);

    [LoggerMessage(EventId = 4102, Level = LogLevel.Information,
        Message = "User task completed: ActivityInstanceId={ActivityInstanceId}")]
    private partial void LogUserTaskCompleted(Guid activityInstanceId);

    [LoggerMessage(EventId = 4103, Level = LogLevel.Information,
        Message = "User task discarded: ActivityInstanceId={ActivityInstanceId}")]
    private partial void LogUserTaskDiscarded(Guid activityInstanceId);

    [LoggerMessage(EventId = 4104, Level = LogLevel.Information,
        Message = "User task {ActivityInstanceId} redefined by an instance migration: activity {ActivityId}")]
    private partial void LogUserTaskRedefined(Guid activityInstanceId, string activityId);
}
