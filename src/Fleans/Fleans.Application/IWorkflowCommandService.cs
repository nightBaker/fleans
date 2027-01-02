using Fleans.Application.Deployments;
using Fleans.Application.QueryModels;
using Fleans.Domain;
using Fleans.Domain.States;
using System.Dynamic;

namespace Fleans.Application;

/// <summary>
/// The writes of the API, the Admin UI and MCP. Each takes the processes its caller may touch
/// (#1269): a process key outside them is a <see cref="ProcessOutsideScopeException"/>, an id
/// outside them an <see cref="IdOutsideScopeException"/>. The user-task commands take none: their
/// callers read the task within the scope first.
/// </summary>
public interface IWorkflowCommandService
{
    Task<Guid> StartWorkflow(string workflowId, ProcessScope scope, ExpandoObject? initialVariables = null, string? businessId = null);
    Task<Guid> StartWorkflowByProcessDefinitionId(string processDefinitionId, ProcessScope scope, string? businessId = null, ExpandoObject? initialVariables = null);
    Task CompleteActivity(Guid workflowInstanceId, string activityId, ExpandoObject variables, ProcessScope scope);
    /// <summary>
    /// Completes one activity instance; ignored once it has completed, failed or been cancelled, so
    /// an external worker can repeat it safely (#979).
    /// </summary>
    Task CompleteActivity(Guid workflowInstanceId, string activityId, Guid activityInstanceId, ExpandoObject variables, ProcessScope scope);
    /// <summary>
    /// Fails one activity instance with a BPMN error code — caught by a matching error boundary or
    /// event sub-process — merging <paramref name="variables"/> into the catching scope. Ignored once
    /// the activity instance has completed, failed or been cancelled (#979).
    /// </summary>
    Task FailActivity(Guid workflowInstanceId, string activityId, Guid activityInstanceId,
        string errorCode, string errorMessage, ExpandoObject? variables, ProcessScope scope);
    /// <summary>
    /// The variables one activity instance sees, read from the instance itself rather than the
    /// eventually consistent read model; <c>null</c> once it is no longer active (#1013). For workers
    /// that report a deferred task later and need to know it is still waiting.
    /// </summary>
    Task<ExpandoObject?> GetActiveActivityVariables(Guid workflowInstanceId, Guid activityInstanceId, ProcessScope scope);
    /// <summary>
    /// Deploys immediately. Throws <see cref="Deployments.DeploymentApprovalRequiredException"/> when
    /// <c>Fleans:Deployments:RequiredApprovals</c> is above 0 — use <see cref="SubmitDeployment"/> then.
    /// </summary>
    Task<ProcessDefinitionSummary> DeployWorkflow(WorkflowDefinition workflow, string bpmnXml, ProcessScope scope);
    /// <summary>
    /// Delivers a message to the running instance subscribed to <paramref name="correlationKey"/>, or
    /// else starts every process with a matching message start event. With an
    /// <paramref name="idempotencyKey"/>, a repeat of the send (same message name and key, within
    /// <c>MessageDeduplicationState.Window</c>) does nothing and returns the first send's outcome (#743).
    /// </summary>
    /// <remarks>
    /// <paramref name="correlationKeys"/> correlates by several named values instead of one
    /// <paramref name="correlationKey"/>; a <paramref name="businessId"/> also restricts delivery to a
    /// running instance with that business id (#1238). No match is the same "not delivered" either way,
    /// and so is a receiver outside <paramref name="scope"/>. An idempotency key whose recorded outcome
    /// names a process outside it is refused with an <see cref="InvalidOperationException"/> (409).
    /// </remarks>
    Task<SendMessageResult> SendMessage(string messageName, string? correlationKey, ExpandoObject variables, ProcessScope scope,
        string? businessId = null, string? idempotencyKey = null,
        IReadOnlyDictionary<string, string>? correlationKeys = null);
    /// <summary>
    /// Broadcasts to the waiting instances and starts the processes inside <paramref name="scope"/>;
    /// the others keep waiting, and the result does not count them.
    /// </summary>
    Task<SendSignalResult> SendSignal(string signalName, ProcessScope scope);

    // User task lifecycle
    Task ClaimUserTask(Guid workflowInstanceId, Guid activityInstanceId, string userId, IReadOnlyList<string> userGroups);
    Task UnclaimUserTask(Guid workflowInstanceId, Guid activityInstanceId);
    Task CompleteUserTask(Guid workflowInstanceId, Guid activityInstanceId, string userId, ExpandoObject variables);
    Task FailUserTask(Guid workflowInstanceId, Guid activityInstanceId, string errorCode, string errorMessage);
    Task CancelUserTask(Guid workflowInstanceId, Guid activityInstanceId, string? reason);

    Task<ProcessDefinitionSummary> DisableProcess(string processDefinitionKey, ProcessScope scope);
    Task<ProcessDefinitionSummary> EnableProcess(string processDefinitionKey, ProcessScope scope);
    Task<EvaluateConditionsResult> EvaluateConditions(string? workflowId, ExpandoObject variables, ProcessScope scope);

    // Deployment requests (#900): the request needs Fleans:Deployments:RequiredApprovals approvals
    // from distinct non-requesters, then deploys itself. With 0 required it deploys on submit.
    // An open request with the same XML and deployDisabled is returned instead of a new one (#1230).
    Task<DeploymentSubmission> SubmitDeployment(string bpmnXml, string requestedBy, string? comment, bool deployDisabled, ProcessScope scope);
    // userGroups: the reviewer's groups, checked against Fleans:Deployments:ReviewerGroups.
    Task<DeploymentRequestState> ApproveDeployment(Guid requestId, string userId, IReadOnlyList<string> userGroups, string? comment, ProcessScope scope);
    Task<DeploymentRequestState> RejectDeployment(Guid requestId, string userId, IReadOnlyList<string> userGroups, string reason, ProcessScope scope);
    Task<DeploymentRequestState> WithdrawDeployment(Guid requestId, string userId, ProcessScope scope);
    Task<DeploymentRequestState> RetryDeployment(Guid requestId, ProcessScope scope);
}

public record EvaluateConditionsResult(List<Guid> StartedInstanceIds, List<string>? Errors = null);

/// <summary>
/// The outcome of a message send. <see cref="WorkflowInstanceIds"/> names the instance that received
/// a correlated delivery (<see cref="Correlated"/>, #1250) or the instances message start events
/// created.
/// </summary>
[GenerateSerializer]
public record SendMessageResult(
    [property: Id(0)] bool Delivered,
    [property: Id(1)] List<Guid>? WorkflowInstanceIds = null,
    [property: Id(2)] bool Correlated = false)
{
    /// <summary>Delivered to the running instance <paramref name="receiverId"/>.</summary>
    public static SendMessageResult CorrelatedTo(Guid receiverId)
        => new(Delivered: true, WorkflowInstanceIds: new List<Guid> { receiverId }, Correlated: true);
}
public record SendSignalResult(int DeliveredCount, List<Guid>? WorkflowInstanceIds = null, List<string>? Errors = null);
