using Fleans.Domain.InstanceMigration;
using Fleans.Application.QueryModels;
using Fleans.Domain;
using Fleans.Domain.States;
using Orleans.Concurrency;
using System.Dynamic;

namespace Fleans.Application.Grains;

public interface IWorkflowInstanceGrain : IWorkflowInstanceCallback, IWorkflowExecutionContext
{
    // Re-declare inherited read-only methods with [ReadOnly] for Orleans concurrency optimization
    [ReadOnly]
    new ValueTask<Guid> GetWorkflowInstanceId();

    [ReadOnly]
    new ValueTask<string?> GetBusinessId();

    [ReadOnly]
    new ValueTask<IReadOnlyDictionary<Guid, ConditionSequenceState[]>> GetConditionSequenceStates();

    [ReadOnly]
    new ValueTask<IReadOnlyList<IActivityExecutionContext>> GetActiveActivities();

    [ReadOnly]
    new ValueTask<IReadOnlyList<IActivityExecutionContext>> GetCompletedActivities();

    [ReadOnly]
    new ValueTask<object?> GetVariable(Guid variablesId, string variableName);

    Task CompleteActivity(string activityId, ExpandoObject variables);
    // CompleteActivity(activityId, activityInstanceId, variables) inherited from IWorkflowInstanceCallback
    Task FailActivity(string activityId, Exception exception);
    // FailActivity(activityId, activityInstanceId, exception) inherited from IWorkflowInstanceCallback

    /// <summary>
    /// Creates and starts this instance in one call and one journal append (#863): the definition,
    /// start activity (default: the process's start event), business id, input variables and — for
    /// a call-activity child — the parent link. Every start path calls this once, after the
    /// process-disabled check (<see cref="IProcessDefinitionGrain.GetStartableDefinition"/>).
    /// A repeated call for an instance already started from the same definition is a no-op.
    /// </summary>
    Task StartWorkflow(
        IWorkflowDefinition workflow,
        string? startActivityId = null,
        string? businessId = null,
        ExpandoObject? variables = null,
        ParentInfo? parent = null);

    // GetVariables(variablesStateId) inherited from IWorkflowInstanceCallback

    /// <summary>
    /// Merged variables of an activity instance's own scope while it is active; <c>null</c> once it
    /// has completed, failed or been cancelled, or for an id this instance doesn't know.
    /// </summary>
    [ReadOnly]
    ValueTask<ExpandoObject?> GetActiveActivityVariables(Guid activityInstanceId);

    // operationId (#657): caller-derived deterministic op-id for at-least-once dedup.
    // The grain consults AppliedOperations/PendingOperations to avoid double-applying retries.
    [AlwaysInterleave]
    // The child's instance id routes the outcome to the call-activity instance that started it, so
    // multi-instance iterations of one call activity each get their own child's result (#782).
    Task OnChildWorkflowCompleted(string operationId, Guid childWorkflowInstanceId, string parentActivityId, ExpandoObject childVariables);
    [AlwaysInterleave]
    Task OnChildWorkflowFailed(string operationId, Guid childWorkflowInstanceId, string parentActivityId, Exception exception);
    [AlwaysInterleave]
    Task<EscalationHandledResult> OnChildEscalationRaised(
        string operationId, Guid escalationInstanceId,
        Guid childWorkflowInstanceId, string hostActivityId,
        string escalationCode, ExpandoObject variables);

    /// <summary>
    /// Cancels this call-activity child because its call activity was cancelled in the parent
    /// (#847). One-way: the parent does not wait, so a child calling back cannot deadlock it.
    /// A no-op once the instance has ended.
    /// </summary>
    [OneWay]
    Task CancelFromParent(string reason);

    /// <summary>
    /// A dispatcher's first claim on a custom task delivery (#818). The instance claimed the task for
    /// <paramref name="reservation"/> (<see cref="Fleans.Domain.Events.ExecuteCustomTaskEvent.DispatchId"/>)
    /// in the same journal batch that published it, so the first delivery takes that claim without a
    /// journal write. A second delivery of the same event, or one this activation did not publish,
    /// claims under a new dispatch id like any other dispatch, and is held while the reservation's
    /// lease runs.
    /// </summary>
    Task<CustomTaskTake> TakeCustomTask(Guid activityInstanceId, Guid reservation);

    /// <summary>
    /// Claims the custom task for one dispatch of it (#818): only a <see cref="CustomTaskClaimResult.Granted"/>
    /// dispatch hands it to a worker. Journaled, so two dispatcher activations of one task cannot
    /// both hold it. The same dispatch claiming again renews <paramref name="lease"/>; <c>null</c>
    /// holds the claim until the activity is settled.
    /// </summary>
    Task<CustomTaskClaimResult> ClaimCustomTask(Guid activityInstanceId, Guid dispatchId, TimeSpan? lease);

    /// <summary>Gives up the dispatch's claim so the task's redelivery can claim it at once. A no-op when it holds none.</summary>
    Task ReleaseCustomTaskClaim(Guid activityInstanceId, Guid dispatchId);

    // User task lifecycle
    Task ClaimUserTask(Guid activityInstanceId, string userId, IReadOnlyList<string> userGroups);
    Task UnclaimUserTask(Guid activityInstanceId);
    Task CompleteUserTask(Guid activityInstanceId, string userId, ExpandoObject variables);
    Task FailUserTask(Guid activityInstanceId, string errorCode, string errorMessage);
    Task CancelUserTask(Guid activityInstanceId, string? reason);

    /// <summary>
    /// Delivers a correlated message. <c>false</c> when nothing in the instance consumed it (a stale
    /// subscription, #847). <paramref name="operationId"/> names the delivery: a retry with the id the
    /// subscription last applied is acknowledged (<c>true</c>) without applying it again (#1155).
    /// </summary>
    Task<bool> HandleMessageDelivery(string operationId, string activityId, Guid hostActivityInstanceId, ExpandoObject variables);
    Task HandleBoundaryMessageFired(string boundaryActivityId, Guid hostActivityInstanceId);
    /// <summary>
    /// Delivers a timer tick; returns the delay until a cycle's next repetition, to re-arm the
    /// reminder with (null: nothing to re-arm).
    /// <paramref name="dueAt"/> is when the tick fell due: a redelivered tick of a repetition that
    /// already fired is ignored (#1137). Null (tests) skips that check.
    /// </summary>
    Task<TimeSpan?> HandleTimerFired(string timerActivityId, Guid hostActivityInstanceId, DateTimeOffset? dueAt = null);
    // operationId (#976): fixed by the signal bucket per subscription and broadcast, so a delivery
    // the stream redelivers is applied once (same ledger as the child callbacks above).
    [AlwaysInterleave]
    Task HandleSignalDelivery(string operationId, string activityId, Guid hostActivityInstanceId);
    [AlwaysInterleave]
    Task HandleBoundarySignalFired(string boundaryActivityId, Guid hostActivityInstanceId);

    /// <summary>
    /// Returns the compensation log — one entry per completed compensable activity,
    /// ordered ascending by <see cref="CompensationLogEntrySnapshot.CompletedAtSequence"/>.
    /// Each entry is annotated with its handler activity ID (resolved from the BPMN model)
    /// and the variable snapshot captured at the activity's completion time.
    /// </summary>
    [ReadOnly]
    ValueTask<IReadOnlyList<CompensationLogEntrySnapshot>> GetCompensationLog();

    /// <summary>
    /// The instance's activities, variables and condition results, for the admin UI and the REST
    /// API. The read model holds these only once the instance completes; until then they come from here.
    /// </summary>
    [ReadOnly]
    ValueTask<InstanceStateSnapshot> GetStateSnapshot();

    /// <summary>
    /// Moves this running instance to another version of its process (#1069): validates the plan
    /// and, unless <paramref name="dryRun"/>, applies it as one journaled transition and rewires
    /// the instance's timers, subscriptions and user tasks. Idempotent per
    /// <paramref name="migrationId"/>: a repeated call returns
    /// <see cref="InstanceMigrationOutcome.AlreadyMigrated"/> and changes nothing.
    /// </summary>
    Task<InstanceMigrationResult> Migrate(string migrationId, MigrationPlan plan, bool dryRun);
}
