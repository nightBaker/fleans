using System.Dynamic;

namespace Fleans.Domain.Events;

/// <summary>
/// Base of every event in the <c>WorkflowInstance</c> journal. Events are immutable facts: an
/// <c>Apply</c> handler reads only the event and the current state — never the clock, never
/// <c>Guid.NewGuid()</c> — so replaying the journal rebuilds exactly the state the live run had.
/// </summary>
/// <remarks>
/// <see cref="OccurredAt"/> is stamped by <c>WorkflowExecution.Stamp</c> (via <c>Emit</c>, or the
/// grain's durable enqueue); event sites never set it.
/// Handlers that record a time (<c>CreatedAt</c>, <c>CompletedAt</c>, …) take it from here.
/// <para>
/// The journal stores events in Orleans binary form (#867), so every event is
/// <c>[GenerateSerializer]</c> with explicit <c>[Id]</c>s and a short <c>[Alias]</c> — the alias is
/// the type tag written into the journal, so keep it short and never reuse one. Collections are
/// <c>List&lt;T&gt;</c> (no Orleans codec for collection-expression arrays).
/// </para>
/// </remarks>
[GenerateSerializer]
public abstract record WorkflowEvent : IDomainEvent
{
    [Id(0)]
    public DateTimeOffset OccurredAt { get; init; }
}

// Workflow lifecycle
// BusinessId (#824): optional caller-supplied business identifier, immutable for the
// instance's lifetime; null when the caller supplied none.
[GenerateSerializer, Alias("ev.WorkflowStarted")]
public record WorkflowStarted([property: Id(0)] Guid InstanceId, [property: Id(1)] string? ProcessDefinitionId, [property: Id(2)] Guid RootVariablesId,
    [property: Id(3)] string? BusinessId = null) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ExecutionStarted")]
public record ExecutionStarted : WorkflowEvent;
[GenerateSerializer, Alias("ev.WorkflowCompleted")]
public record WorkflowCompleted : WorkflowEvent;
[GenerateSerializer, Alias("ev.WorkflowCancelled")]
public record WorkflowCancelled([property: Id(0)] string Reason) : WorkflowEvent;
/// <summary>
/// The instance terminated because an unhandled activity failure left it with no live
/// tokens (no active activities, no completed root end event), or because a root-scope event
/// sub-process listener could not be registered — then <c>FailedActivityId</c> is that
/// start event and <c>FailedActivityInstanceId</c> is the instance id, its listener host.
/// Carries the failure that ended it so the terminal state is self-describing (#762).
/// </summary>
[GenerateSerializer, Alias("ev.WorkflowFailed")]
public record WorkflowFailed(
    [property: Id(0)] string FailedActivityId, [property: Id(1)] Guid FailedActivityInstanceId, [property: Id(2)] string ErrorCode, [property: Id(3)] string ErrorMessage) : WorkflowEvent;

// Activity lifecycle
[GenerateSerializer, Alias("ev.ActivitySpawned")]
public record ActivitySpawned(
    [property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] string ActivityId, [property: Id(2)] string ActivityType,
    [property: Id(3)] Guid VariablesId, [property: Id(4)] Guid? ScopeId, [property: Id(5)] int? MultiInstanceIndex,
    [property: Id(6)] Guid? TokenId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ActivityExecutionStarted")]
public record ActivityExecutionStarted([property: Id(0)] Guid ActivityInstanceId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ActivityCompleted")]
public record ActivityCompleted(
    [property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] Guid VariablesId, [property: Id(2)] ExpandoObject Variables) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ActivityFailed")]
public record ActivityFailed(
    [property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] string ErrorCode, [property: Id(2)] string ErrorMessage) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ActivityExecutionReset")]
public record ActivityExecutionReset([property: Id(0)] Guid ActivityInstanceId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ActivityCancelled")]
public record ActivityCancelled([property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] string Reason) : WorkflowEvent;
[GenerateSerializer, Alias("ev.MultiInstanceTotalSet")]
public record MultiInstanceTotalSet([property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] int Total) : WorkflowEvent;

// Variable management
[GenerateSerializer, Alias("ev.VariablesMerged")]
public record VariablesMerged([property: Id(0)] Guid VariablesId, [property: Id(1)] ExpandoObject Variables) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ChildVariableScopeCreated")]
public record ChildVariableScopeCreated([property: Id(0)] Guid ScopeId, [property: Id(1)] Guid ParentScopeId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.VariableScopeCloned")]
public record VariableScopeCloned([property: Id(0)] Guid NewScopeId, [property: Id(1)] Guid SourceScopeId, [property: Id(2)] bool Detached = false) : WorkflowEvent;
[GenerateSerializer, Alias("ev.VariableScopeTrimmed")]
public record VariableScopeTrimmed([property: Id(0)] Guid ScopeId, [property: Id(1)] List<string> RemovedNames) : WorkflowEvent;
[GenerateSerializer, Alias("ev.VariableScopesRemoved")]
public record VariableScopesRemoved([property: Id(0)] List<Guid> ScopeIds) : WorkflowEvent;

/// <summary>
/// An activity's <c>fleans:input</c> mappings were evaluated: a local scope <see cref="ScopeId"/>
/// (child of the activity's scope) now holds <see cref="Variables"/>, and the activity executes
/// against it.
/// </summary>
[GenerateSerializer, Alias("ev.ActivityInputScopeOpened")]
public record ActivityInputScopeOpened(
    [property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] Guid ScopeId, [property: Id(2)] ExpandoObject Variables) : WorkflowEvent;

/// <summary>
/// Tracks the binding between a scope-host activity instance (SubProcess or
/// Transaction) and its own execution-scope variables id, so that scope
/// completion can disambiguate the host's own scope from sibling
/// EventSubProcess handler scopes that share the host's parent variables id.
/// Emitted from <c>ProcessOpenSubProcess</c>; cleanup is folded into
/// <c>ApplyActivityCompleted</c>/<c>ApplyActivityCancelled</c>.
/// </summary>
[GenerateSerializer, Alias("ev.ScopeHostExecutionScopeOpened")]
public record ScopeHostExecutionScopeOpened([property: Id(0)] Guid HostInstanceId, [property: Id(1)] Guid ExecutionScopeId) : WorkflowEvent;

// Gateway/token management
[GenerateSerializer, Alias("ev.ConditionSequencesAdded")]
public record ConditionSequencesAdded(
    [property: Id(0)] Guid GatewayInstanceId, [property: Id(1)] string[] SequenceFlowIds) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ConditionSequenceEvaluated")]
public record ConditionSequenceEvaluated(
    [property: Id(0)] Guid GatewayInstanceId, [property: Id(1)] string SequenceFlowId, [property: Id(2)] bool Result) : WorkflowEvent;
[GenerateSerializer, Alias("ev.GatewayForkCreated")]
public record GatewayForkCreated([property: Id(0)] Guid ForkInstanceId, [property: Id(1)] Guid? ConsumedTokenId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.GatewayForkTokenAdded")]
public record GatewayForkTokenAdded([property: Id(0)] Guid ForkInstanceId, [property: Id(1)] Guid TokenId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.GatewayForkRemoved")]
public record GatewayForkRemoved([property: Id(0)] Guid ForkInstanceId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ComplexGatewayJoinStateCreated")]
public record ComplexGatewayJoinStateCreated([property: Id(0)] string GatewayActivityId, [property: Id(1)] Guid FirstActivityInstanceId, [property: Id(2)] string ActivationCondition, [property: Id(3)] Guid WorkflowInstanceId, [property: Id(4)] Guid? ScopeId = null) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ComplexGatewayJoinStateTokenIncremented")]
public record ComplexGatewayJoinStateTokenIncremented([property: Id(0)] string GatewayActivityId, [property: Id(1)] Guid? ScopeId = null) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ComplexGatewayJoinStateFired")]
public record ComplexGatewayJoinStateFired([property: Id(0)] string GatewayActivityId, [property: Id(1)] Guid? ScopeId = null, [property: Id(2)] int? ExpectedTokenCount = null) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ComplexGatewayJoinStateRemoved")]
public record ComplexGatewayJoinStateRemoved([property: Id(0)] string GatewayActivityId, [property: Id(1)] Guid? ScopeId = null) : WorkflowEvent;

// Parent/child
[GenerateSerializer, Alias("ev.ParentInfoSet")]
public record ParentInfoSet([property: Id(0)] Guid ParentInstanceId, [property: Id(1)] string ParentActivityId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ChildWorkflowLinked")]
public record ChildWorkflowLinked([property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] Guid ChildWorkflowInstanceId) : WorkflowEvent;

// User task lifecycle
[GenerateSerializer, Alias("ev.UserTaskRegistered")]
public record UserTaskRegistered(
    [property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] string? Assignee,
    [property: Id(2)] List<string> CandidateGroups, [property: Id(3)] List<string> CandidateUsers,
    [property: Id(4)] List<string>? ExpectedOutputVariables) : WorkflowEvent;
[GenerateSerializer, Alias("ev.UserTaskClaimed")]
public record UserTaskClaimed([property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] string UserId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.UserTaskUnclaimed")]
public record UserTaskUnclaimed([property: Id(0)] Guid ActivityInstanceId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.UserTaskUnregistered")]
public record UserTaskUnregistered([property: Id(0)] Guid ActivityInstanceId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.UserTaskFailed")]
public record UserTaskFailed([property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] string ActivityId, [property: Id(2)] string ErrorCode, [property: Id(3)] string ErrorMessage) : WorkflowEvent;
[GenerateSerializer, Alias("ev.UserTaskCancelled")]
public record UserTaskCancelled([property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] string ActivityId, [property: Id(2)] string? Reason) : WorkflowEvent;

// Escalation
[GenerateSerializer, Alias("ev.EscalationUncaughtRaised")]
public record EscalationUncaughtRaised(
    [property: Id(0)] string EscalationCode, [property: Id(1)] string SourceActivityId) : WorkflowEvent;

// Custom-task claims (#818): the dispatch that may run a custom task. A claim held by another
// dispatch and not yet expired at OccurredAt wins on Apply, so the first of two concurrent claims
// keeps the task even when both are journaled.
[GenerateSerializer, Alias("ev.CustomTaskClaimed")]
public record CustomTaskClaimed(
    [property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] Guid DispatchId,
    [property: Id(2)] DateTimeOffset? LeaseUntil) : WorkflowEvent;
[GenerateSerializer, Alias("ev.CustomTaskClaimReleased")]
public record CustomTaskClaimReleased([property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] Guid DispatchId) : WorkflowEvent;

// Timer fire tracking: a non-interrupting timer's remaining cycle (or, for a one-shot timer, its
// own definition: it fired and is spent), and the due time of the tick that fired it, so a
// redelivered tick of the same repetition is recognised (#1137). Null RemainingCycle drops the row.
[GenerateSerializer, Alias("ev.TimerCycleUpdated")]
public record TimerCycleUpdated(
    [property: Id(0)] Guid HostActivityInstanceId, [property: Id(1)] string TimerActivityId,
    [property: Id(2)] Activities.TimerDefinition? RemainingCycle,
    [property: Id(3)] DateTimeOffset? FiredDueAt = null) : WorkflowEvent;

// A message delivery a subscription applied, by the correlation grain's operation id, so a retry of
// a delivery whose call failed after it applied is acknowledged instead of applied again (#1155).
[GenerateSerializer, Alias("ev.MessageDeliveryApplied")]
public record MessageDeliveryApplied(
    [property: Id(0)] Guid HostActivityInstanceId, [property: Id(1)] string ActivityId,
    [property: Id(2)] string OperationId) : WorkflowEvent;

// The correlation key a message listener subscribes with. Re-arming and unsubscribing the listener
// use this key instead of reading the variables again, which may have changed meanwhile (#1258).
[GenerateSerializer, Alias("ev.MessageSubscribed")]
public record MessageSubscribed(
    [property: Id(0)] Guid HostActivityInstanceId, [property: Id(1)] string ActivityId,
    [property: Id(2)] string MessageName, [property: Id(3)] string CorrelationKey) : WorkflowEvent;

// Conditional event watchers
[GenerateSerializer, Alias("ev.ConditionalWatcherRegistered")]
public record ConditionalWatcherRegistered(
    [property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] string ActivityId, [property: Id(2)] string ConditionExpression,
    [property: Id(3)] Guid VariablesId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ConditionalWatcherFired")]
public record ConditionalWatcherFired([property: Id(0)] Guid ActivityInstanceId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ConditionalWatcherCleared")]
public record ConditionalWatcherCleared([property: Id(0)] Guid ActivityInstanceId) : WorkflowEvent;
[GenerateSerializer, Alias("ev.ConditionalWatcherResultUpdated")]
public record ConditionalWatcherResultUpdated([property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] bool Result) : WorkflowEvent;

// Compensation
[GenerateSerializer, Alias("ev.CompensableActivitySnapshotRecorded")]
public record CompensableActivitySnapshotRecorded(
    [property: Id(0)] Guid ActivityInstanceId,
    [property: Id(1)] string ActivityDefinitionId,
    [property: Id(2)] ExpandoObject VariablesSnapshot,
    [property: Id(3)] Guid? ScopeId) : WorkflowEvent;

[GenerateSerializer, Alias("ev.CompensationWalkStarted")]
public record CompensationWalkStarted(
    [property: Id(0)] Guid? ScopeId,
    [property: Id(1)] string? TargetActivityRef,
    [property: Id(2)] int HandlerCount,
    [property: Id(3)] Guid ThrowerActivityInstanceId) : WorkflowEvent;

/// <summary>
/// A compensation throw reached a scope whose walk is still running. It waits for that walk and
/// is dispatched again when it ends, so the same snapshots are not compensated twice (#1141).
/// </summary>
[GenerateSerializer, Alias("ev.CompensationThrowQueued")]
public record CompensationThrowQueued(
    [property: Id(0)] Guid? ScopeId,
    [property: Id(1)] Guid ThrowerActivityInstanceId,
    [property: Id(2)] string? TargetActivityRef) : WorkflowEvent;

[GenerateSerializer, Alias("ev.CompensationHandlerSpawned")]
public record CompensationHandlerSpawned(
    [property: Id(0)] Guid HandlerInstanceId,
    [property: Id(1)] string CompensableActivityDefinitionId,
    [property: Id(2)] string HandlerActivityId,
    [property: Id(3)] Guid? ScopeId,
    // The compensated activity instance: the snapshot this handler runs for (#841).
    [property: Id(4)] Guid CompensatedActivityInstanceId) : WorkflowEvent;

[GenerateSerializer, Alias("ev.CompensationEntryMarkedCompensated")]
public record CompensationEntryMarkedCompensated(
    [property: Id(0)] string ActivityDefinitionId,
    [property: Id(1)] Guid? ScopeId,
    [property: Id(2)] Guid CompensatedActivityInstanceId) : WorkflowEvent;

[GenerateSerializer, Alias("ev.CompensationWalkCompleted")]
public record CompensationWalkCompleted([property: Id(0)] Guid? ScopeId) : WorkflowEvent;

[GenerateSerializer, Alias("ev.CompensationWalkFailed")]
public record CompensationWalkFailed(
    [property: Id(0)] Guid? ScopeId,
    [property: Id(1)] Guid HandlerInstanceId,
    [property: Id(2)] string ErrorCode,
    [property: Id(3)] string ErrorMessage) : WorkflowEvent;

[GenerateSerializer, Alias("ev.CompensationWalkAborted")]
public record CompensationWalkAborted(
    [property: Id(0)] Guid? ScopeId,
    [property: Id(1)] string Reason) : WorkflowEvent;

// Transaction Sub-Process outcome
[GenerateSerializer, Alias("ev.TransactionOutcomeSet")]
public record TransactionOutcomeSet(
    [property: Id(0)] Guid TransactionInstanceId,
    [property: Id(1)] States.TransactionOutcome Outcome,
    [property: Id(2)] string? ErrorCode,
    [property: Id(3)] string? ErrorMessage) : WorkflowEvent;

// Instance migration (#1069)
/// <summary>
/// The instance moved from one version of its process to another. <see cref="Mappings"/> holds
/// only the pairs that change an element id; every other element keeps its id. Apply renames the
/// running state (active entries, timer cycles, conditional watchers, join states, uncompensated
/// compensation log entries) and leaves finished entries alone — history describes what really ran.
/// </summary>
[GenerateSerializer, Alias("ev.InstanceMigrated")]
public record InstanceMigrated(
    [property: Id(0)] string SourceProcessDefinitionId,
    [property: Id(1)] string TargetProcessDefinitionId,
    [property: Id(2)] List<InstanceMigration.ActivityMapping> Mappings,
    [property: Id(3)] string MigrationId) : WorkflowEvent;

/// <summary>
/// A migration replaced a waiting user task's assignment (assignee, candidates, expected outputs)
/// with the target version's. A claim is kept; when the claimant no longer qualifies, a
/// <see cref="UserTaskUnclaimed"/> follows.
/// </summary>
[GenerateSerializer, Alias("ev.UserTaskRedefined")]
public record UserTaskRedefined(
    [property: Id(0)] Guid ActivityInstanceId, [property: Id(1)] string? Assignee,
    [property: Id(2)] List<string> CandidateGroups, [property: Id(3)] List<string> CandidateUsers,
    [property: Id(4)] List<string>? ExpectedOutputVariables) : WorkflowEvent;
