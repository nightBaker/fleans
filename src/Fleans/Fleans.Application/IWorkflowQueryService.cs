using Fleans.Application.DTOs;
using Fleans.Application.QueryModels;
using Fleans.Domain.States;

namespace Fleans.Application;

/// <summary>
/// Reads of the engine's state. Every method that touches a process takes the caller's
/// <see cref="ProcessScope"/> (#1269), without a default so that no call site can forget it: what is
/// outside it reads as absent — <c>null</c> / empty, or left out of lists and their counts. Calls the
/// engine makes itself pass <see cref="ProcessScope.All"/>, which adds no lookup and no predicate.
/// </summary>
public interface IWorkflowQueryService
{
    /// <summary>
    /// Whether the instance exists and its process is in <paramref name="scope"/>. True at once, without
    /// a lookup, for <see cref="ProcessScope.All"/>.
    /// </summary>
    Task<bool> IsInstanceInScope(Guid workflowInstanceId, ProcessScope scope);

    Task<InstanceStateSnapshot?> GetStateSnapshot(Guid workflowInstanceId, ProcessScope scope);
    Task<int> GetMaxVersionByKeyAsync(string processDefinitionKey, ProcessScope scope);
    Task<PagedResult<ProcessDefinitionSummary>> GetAllProcessDefinitions(PageRequest page, ProcessScope scope);
    Task<PagedResult<ProcessDefinitionGroup>> GetProcessDefinitionGroups(PageRequest page, ProcessScope scope);
    /// <param name="businessId">Exact-match filter on the instance business id; unlike a Sieve
    /// <c>filters</c> term it may contain <c>,</c> and <c>|</c>.</param>
    Task<PagedResult<WorkflowInstanceInfo>> GetInstancesByKey(string processDefinitionKey, PageRequest page, ProcessScope scope, string? businessId = null);
    /// <inheritdoc cref="GetInstancesByKey"/>
    Task<PagedResult<WorkflowInstanceInfo>> GetInstancesByKeyAndVersion(string key, int version, PageRequest page, ProcessScope scope, string? businessId = null);
    Task<string?> GetBpmnXml(Guid instanceId, ProcessScope scope);
    Task<string?> GetBpmnXmlByKey(string processDefinitionKey, ProcessScope scope);
    Task<string?> GetBpmnXmlByKeyAndVersion(string key, int version, ProcessScope scope);
    /// <summary>The id of version <paramref name="version"/> of process <paramref name="key"/>; null when it is not deployed.</summary>
    Task<string?> GetProcessDefinitionId(string key, int version, ProcessScope scope);

    /// <summary>
    /// A keyset page of the running (started, not finished) instances of one process definition
    /// version, ordered by id: the ids after <paramref name="afterId"/>, at most <paramref name="limit"/>.
    /// Read from the read model, which lags the grains — a caller acting on them re-checks each
    /// instance (#1069).
    /// </summary>
    Task<IReadOnlyList<Guid>> GetRunningInstanceIds(string processDefinitionId, Guid? afterId, int limit, ProcessScope scope);

    /// <summary>How many instances of one process definition version are running, per the read model.</summary>
    Task<int> CountRunningInstances(string processDefinitionId, ProcessScope scope);
    /// <summary>Lists pending user tasks using an explicit, normalized page request.</summary>
    Task<PagedResult<UserTaskResponse>> GetPendingUserTasks(string? assignee, string? candidateGroup, PageRequest page, ProcessScope scope);
    Task<UserTaskResponse?> GetUserTask(Guid activityInstanceId, ProcessScope scope);
    Task<bool> UserTaskExists(Guid activityInstanceId, ProcessScope scope);
    Task<IReadOnlyList<UserTaskState>> GetActiveUserTasksForWorkflow(Guid workflowInstanceId, ProcessScope scope);
    // Registered events for the admin /events page (#754): one page per section, ordered by
    // the table's key. search (case-sensitive substring) matches the message/signal name or
    // the process definition key; blank lists everything.
    Task<PagedResult<MessageStartEventRow>> GetMessageStartEvents(PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default);
    Task<PagedResult<SignalStartEventRow>> GetSignalStartEvents(PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default);
    /// <summary>Only listeners still registered (<c>IsRegistered</c>).</summary>
    Task<PagedResult<ConditionalStartEventRow>> GetConditionalStartEvents(PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default);
    Task<PagedResult<MessageSubscriptionRow>> GetActiveMessageSubscriptions(PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default);
    Task<PagedResult<SignalSubscriptionRow>> GetActiveSignalSubscriptions(PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default);

    /// <summary>Deployment requests (#900), newest first; all statuses when <paramref name="status"/> is null.</summary>
    Task<IReadOnlyList<DeploymentRequestSummary>> GetDeploymentRequests(ProcessScope scope, DeploymentRequestStatus? status = null, int limit = 100);
    /// <summary>
    /// The versions of <paramref name="processDefinitionKeys"/> with a hash of each version's BPMN,
    /// newest first per key; only each key's latest version when <paramref name="latestOnly"/>.
    /// Unknown keys are left out.
    /// </summary>
    Task<IReadOnlyList<ProcessVersionFingerprint>> GetVersionFingerprints(
        IReadOnlyCollection<string> processDefinitionKeys, bool latestOnly, ProcessScope scope);
    /// <summary>One deployment request with its BPMN XML, or <c>null</c>.</summary>
    Task<DeploymentRequestState?> GetDeploymentRequest(Guid requestId, ProcessScope scope);
    /// <summary>
    /// The oldest open (Pending or Approved) deployment request for exactly <paramref name="bpmnXml"/>
    /// and <paramref name="deployDisabled"/>, or <c>null</c> (#1230). Same XML means same process key,
    /// which the caller has already checked, so this takes no scope.
    /// </summary>
    Task<DeploymentRequestState?> FindOpenDeploymentRequest(string bpmnXml, bool deployDisabled);
}
