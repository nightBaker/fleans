using Fleans.Domain.Events;
using Fleans.Domain.States;

namespace Fleans.Application.LifecycleEvents;

/// <summary>
/// Turns a drained batch of journal events into the public lifecycle events (#1166). An explicit
/// allow-list: a domain event is public only through a case below, everything else (variables,
/// gateways, compensation, scopes…) maps to nothing, so the domain can change without changing the
/// public contract. <c>WorkflowLifecycleEventMapperTests</c> fails when a new domain event is
/// neither mapped (<see cref="MappedEventTypes"/>) nor listed there as internal.
/// </summary>
/// <remarks>
/// Pure. Called with the state <b>after</b> the whole batch was applied and before it is appended,
/// so a finished user task's entry is still there (pruning runs after the append, #1050) and tells
/// how it ended. The end of a user task is read from <see cref="UserTaskUnregistered"/>, which every
/// way out of a user task emits after the entry's terminal event — the same rule
/// <c>BuildUserTaskCleanupEffects</c> uses for the task record — so each task ends exactly once.
/// </remarks>
public static class WorkflowLifecycleEventMapper
{
    /// <summary>The domain events that can produce a public event.</summary>
    public static readonly IReadOnlySet<Type> MappedEventTypes = new HashSet<Type>
    {
        typeof(UserTaskRegistered),
        typeof(UserTaskClaimed),
        typeof(UserTaskUnclaimed),
        typeof(UserTaskUnregistered),
        typeof(WorkflowCompleted),
        typeof(WorkflowFailed),
        typeof(WorkflowCancelled),
    };

    /// <param name="events">The batch, in journal order.</param>
    /// <param name="firstSequence">The journal position of <paramref name="events"/>[0].</param>
    public static List<WorkflowLifecycleEvent> Map(
        IReadOnlyList<WorkflowEvent> events, WorkflowInstanceState state, string workflowId, long firstSequence)
    {
        var result = new List<WorkflowLifecycleEvent>();
        for (var i = 0; i < events.Count; i++)
        {
            var mapped = Map(events[i], state, workflowId, firstSequence + i);
            if (mapped is not null)
                result.Add(mapped);
        }
        return result;
    }

    private static WorkflowLifecycleEvent? Map(WorkflowEvent e, WorkflowInstanceState state, string workflowId, long sequence)
    {
        WorkflowLifecycleEvent Event(LifecycleEventType type) => new(
            type, state.Id, workflowId, state.ProcessDefinitionId, state.BusinessId, e.OccurredAt, sequence);

        return e switch
        {
            UserTaskRegistered r => Event(LifecycleEventType.UserTaskCreated) with
            {
                ActivityInstanceId = r.ActivityInstanceId,
                ActivityId = state.FindEntry(r.ActivityInstanceId)?.ActivityId,
                Assignee = r.Assignee,
                CandidateUsers = [.. r.CandidateUsers],
                CandidateGroups = [.. r.CandidateGroups],
            },
            UserTaskClaimed c => Event(LifecycleEventType.UserTaskAssigned) with
            {
                ActivityInstanceId = c.ActivityInstanceId,
                ActivityId = state.FindEntry(c.ActivityInstanceId)?.ActivityId,
                UserId = c.UserId,
            },
            UserTaskUnclaimed u => Event(LifecycleEventType.UserTaskUnassigned) with
            {
                ActivityInstanceId = u.ActivityInstanceId,
                ActivityId = state.FindEntry(u.ActivityInstanceId)?.ActivityId,
            },
            UserTaskUnregistered u => UserTaskEnded(Event, u.ActivityInstanceId, state),
            WorkflowCompleted => Event(LifecycleEventType.WorkflowCompleted),
            WorkflowFailed f => Event(LifecycleEventType.WorkflowFailed) with
            {
                // A root event sub-process start that failed to register names the instance itself.
                ActivityInstanceId = f.FailedActivityInstanceId == state.Id ? null : f.FailedActivityInstanceId,
                ActivityId = f.FailedActivityId,
                ErrorCode = f.ErrorCode,
                ErrorMessage = f.ErrorMessage,
            },
            WorkflowCancelled c => Event(LifecycleEventType.WorkflowCancelled) with { Reason = c.Reason },
            _ => null,
        };
    }

    private static WorkflowLifecycleEvent UserTaskEnded(
        Func<LifecycleEventType, WorkflowLifecycleEvent> create, Guid activityInstanceId, WorkflowInstanceState state)
    {
        var entry = state.FindEntry(activityInstanceId);
        // Same order as BuildUserTaskCleanupEffects: a cancelled entry may also carry an error.
        var type = entry switch
        {
            { IsCancelled: true } => LifecycleEventType.UserTaskCancelled,
            { ErrorCode: not null } => LifecycleEventType.UserTaskFailed,
            _ => LifecycleEventType.UserTaskCompleted,
        };
        return create(type) with
        {
            ActivityInstanceId = activityInstanceId,
            ActivityId = entry?.ActivityId,
            ErrorCode = type == LifecycleEventType.UserTaskFailed ? entry!.ErrorCode : null,
            ErrorMessage = type == LifecycleEventType.UserTaskFailed ? entry!.ErrorMessage : null,
        };
    }
}
