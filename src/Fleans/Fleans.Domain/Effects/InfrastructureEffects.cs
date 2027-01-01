using System.Dynamic;
using Fleans.Domain.Events;
using Fleans.Domain.States;

namespace Fleans.Domain.Effects;

public interface IInfrastructureEffect { }

// Timer
public record RegisterTimerEffect(
    Guid WorkflowInstanceId, Guid HostActivityInstanceId,
    string TimerActivityId, TimeSpan DueTime) : IInfrastructureEffect;
public record UnregisterTimerEffect(
    Guid WorkflowInstanceId, Guid HostActivityInstanceId,
    string TimerActivityId) : IInfrastructureEffect;

// Message
/// <param name="CorrelationKey">The canonical correlation value (<see cref="MessageCorrelationValue"/>).</param>
/// <param name="BusinessId">The instance's business id: a send that names one delivers only to an
/// instance with the same one (#1238).</param>
/// <param name="ProcessDefinitionKey">The process of the instance, which process roles are checked against (#1269).</param>
public record SubscribeMessageEffect(
    string MessageName, string CorrelationKey,
    Guid WorkflowInstanceId, string ActivityId, Guid HostActivityInstanceId,
    string ProcessDefinitionKey,
    string? BusinessId = null) : IInfrastructureEffect;
/// <summary>
/// Removes the subscription the listener hosted by <paramref name="HostActivityInstanceId"/> holds
/// on the key; a subscription of anyone else on that key is left alone (#1258).
/// </summary>
/// <param name="CorrelationKey">The canonical correlation value the listener subscribed with
/// (<see cref="MessageCorrelationValue"/>).</param>
public record UnsubscribeMessageEffect(
    string MessageName, string CorrelationKey,
    Guid WorkflowInstanceId, Guid HostActivityInstanceId) : IInfrastructureEffect;

// Signal
/// <param name="ProcessDefinitionKey">The process of the instance, which process roles are checked against (#1269).</param>
public record SubscribeSignalEffect(
    string SignalName, Guid WorkflowInstanceId,
    string ActivityId, Guid HostActivityInstanceId, string ProcessDefinitionKey) : IInfrastructureEffect;
public record UnsubscribeSignalEffect(
    string SignalName, Guid WorkflowInstanceId, string ActivityId, Guid HostActivityInstanceId) : IInfrastructureEffect;
public record ThrowSignalEffect(string SignalName) : IInfrastructureEffect;

// Child workflows
public record StartChildWorkflowEffect(
    Guid ChildInstanceId, string ProcessDefinitionKey,
    ExpandoObject InputVariables, string ParentActivityId,
    Guid ParentActivityInstanceId) : IInfrastructureEffect;
/// <summary>A call activity was cancelled: its child instance is cancelled too (#847).</summary>
public record CancelChildWorkflowEffect(Guid ChildInstanceId, string Reason) : IInfrastructureEffect;

// Custom tasks
/// <summary>
/// A custom task was cancelled while a dispatch held it: that dispatch stops waiting and tells its
/// worker to cancel the handler's token (#786).
/// </summary>
public record CancelCustomTaskEffect(Guid ActivityInstanceId, Guid DispatchId) : IInfrastructureEffect;

// Parent notifications
public record NotifyParentCompletedEffect(
    Guid ParentInstanceId, string ParentActivityId,
    ExpandoObject Variables) : IInfrastructureEffect;
public record NotifyParentFailedEffect(
    Guid ParentInstanceId, string ParentActivityId,
    Exception Exception) : IInfrastructureEffect;

// User task
/// <param name="ProcessDefinitionKey">The process of the instance, which process roles are checked against (#1269).</param>
public record RegisterUserTaskEffect(
    Guid WorkflowInstanceId, string ProcessDefinitionKey, Guid ActivityInstanceId, string ActivityId,
    string? Assignee, IReadOnlyList<string> CandidateGroups,
    IReadOnlyList<string> CandidateUsers,
    IReadOnlyList<string>? ExpectedOutputVariables) : IInfrastructureEffect;
/// <summary>Closes the task record with its final state: Completed, Failed or Cancelled.</summary>
public record CompleteUserTaskPersistenceEffect(
    Guid ActivityInstanceId,
    UserTaskLifecycleState FinalState = UserTaskLifecycleState.Completed) : IInfrastructureEffect;
public record UpdateUserTaskClaimEffect(
    Guid ActivityInstanceId, string? ClaimedBy,
    UserTaskLifecycleState TaskState) : IInfrastructureEffect;

// Escalation
// EscalationInstanceId carries the originating throw's activity-instance id (a raw domain Guid)
// so the application layer can derive a deterministic, per-throw op-id for dedup across retries
// and re-escalation hops (#657). It stays a Guid here — the "child-escalation:{guid}" string is
// formatted in the application layer per the domain-purity rule.
public record NotifyParentEscalationRaisedEffect(
    Guid ParentWorkflowInstanceId,
    Guid ChildWorkflowInstanceId,
    string HostActivityId,
    string EscalationCode,
    ExpandoObject Variables,
    Guid EscalationInstanceId) : IInfrastructureEffect;

// Event publishing
public record PublishDomainEventEffect(IDomainEvent Event) : IInfrastructureEffect;

// Instance migration (#1069): a waiting user task's id or assignment changed with the version.
public record RedefineUserTaskEffect(
    Guid ActivityInstanceId, string ActivityId,
    string? Assignee, IReadOnlyList<string> CandidateGroups,
    IReadOnlyList<string> CandidateUsers,
    IReadOnlyList<string>? ExpectedOutputVariables) : IInfrastructureEffect;
