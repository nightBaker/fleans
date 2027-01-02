namespace Fleans.Application.LifecycleEvents;

/// <summary>
/// The public workflow lifecycle event types (#1166, <c>workflow_lifecycle_events.proto</c>). A
/// closed set: each one is produced by <see cref="WorkflowLifecycleEventMapper"/> from the
/// journal's domain events, never sent as a domain event itself.
/// </summary>
[GenerateSerializer]
public enum LifecycleEventType
{
    UserTaskCreated = 1,
    UserTaskAssigned = 2,
    UserTaskUnassigned = 3,
    UserTaskCompleted = 4,
    UserTaskCancelled = 5,
    UserTaskFailed = 6,
    WorkflowCompleted = 7,
    WorkflowFailed = 8,
    WorkflowCancelled = 9,
}

/// <summary>
/// One public lifecycle event, as the engine hands it to the subscribers' gRPC streams. Flat: the
/// fields a type does not use are <c>null</c>; the gRPC service turns it into the proto's
/// <c>oneof payload</c>.
/// </summary>
/// <param name="Sequence">The domain event's position in the instance's journal.</param>
/// <param name="UserId">The claiming user of <see cref="LifecycleEventType.UserTaskAssigned"/>.</param>
/// <param name="Reason">The reason of <see cref="LifecycleEventType.WorkflowCancelled"/>.</param>
[GenerateSerializer]
public sealed record WorkflowLifecycleEvent(
    [property: Id(0)] LifecycleEventType Type,
    [property: Id(1)] Guid WorkflowInstanceId,
    [property: Id(2)] string WorkflowId,
    [property: Id(3)] string? ProcessDefinitionId,
    [property: Id(4)] string? BusinessId,
    [property: Id(5)] DateTimeOffset OccurredAt,
    [property: Id(6)] long Sequence,
    [property: Id(7)] Guid? ActivityInstanceId = null,
    [property: Id(8)] string? ActivityId = null,
    [property: Id(9)] string? Assignee = null,
    [property: Id(10)] List<string>? CandidateUsers = null,
    [property: Id(11)] List<string>? CandidateGroups = null,
    [property: Id(12)] string? UserId = null,
    [property: Id(13)] string? ErrorCode = null,
    [property: Id(14)] string? ErrorMessage = null,
    [property: Id(15)] string? Reason = null)
{
    /// <summary><c>"{instance}:{sequence}"</c>: stable across deliveries, so subscribers can dedupe on it.</summary>
    public string EventId => $"{WorkflowInstanceId:D}:{Sequence}";
}

/// <summary>
/// What one subscriber receives. An empty <see cref="Types"/> takes every type; a <c>null</c>
/// <see cref="WorkflowId"/> / <see cref="WorkflowInstanceId"/> every process / instance. Always limited
/// to the processes of <see cref="Scope"/>, the subscriber's grants (#1269).
/// </summary>
[GenerateSerializer]
public sealed record LifecycleEventFilter(
    [property: Id(0)] List<LifecycleEventType> Types,
    [property: Id(1)] ProcessScope Scope,
    [property: Id(2)] string? WorkflowId = null,
    [property: Id(3)] Guid? WorkflowInstanceId = null)
{
    public bool Matches(WorkflowLifecycleEvent evt) =>
        (Types.Count == 0 || Types.Contains(evt.Type))
        && Scope.Contains(evt.WorkflowId)
        && (WorkflowId is null || string.Equals(WorkflowId, evt.WorkflowId, StringComparison.Ordinal))
        && (WorkflowInstanceId is null || WorkflowInstanceId == evt.WorkflowInstanceId);
}
