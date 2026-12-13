using Fleans.Application.DTOs;
using Fleans.Application.QueryModels;
using Fleans.Domain.States;

namespace Fleans.Application;

public interface IWorkflowQueryService
{
    Task<InstanceStateSnapshot?> GetStateSnapshot(Guid workflowInstanceId);
    Task<int> GetMaxVersionByKeyAsync(string processDefinitionKey);
    Task<PagedResult<ProcessDefinitionSummary>> GetAllProcessDefinitions(PageRequest page);
    Task<PagedResult<ProcessDefinitionGroup>> GetProcessDefinitionGroups(PageRequest page);
    /// <param name="businessId">Exact-match filter on the instance business id; unlike a Sieve
    /// <c>filters</c> term it may contain <c>,</c> and <c>|</c>.</param>
    Task<PagedResult<WorkflowInstanceInfo>> GetInstancesByKey(string processDefinitionKey, PageRequest page, string? businessId = null);
    /// <inheritdoc cref="GetInstancesByKey"/>
    Task<PagedResult<WorkflowInstanceInfo>> GetInstancesByKeyAndVersion(string key, int version, PageRequest page, string? businessId = null);
    Task<string?> GetBpmnXml(Guid instanceId);
    Task<string?> GetBpmnXmlByKey(string processDefinitionKey);
    Task<string?> GetBpmnXmlByKeyAndVersion(string key, int version);
    /// <summary>The id of version <paramref name="version"/> of process <paramref name="key"/>; null when it is not deployed.</summary>
    Task<string?> GetProcessDefinitionId(string key, int version);

    /// <summary>
    /// A keyset page of the running (started, not finished) instances of one process definition
    /// version, ordered by id: the ids after <paramref name="afterId"/>, at most <paramref name="limit"/>.
    /// Read from the read model, which lags the grains — a caller acting on them re-checks each
    /// instance (#1069).
    /// </summary>
    Task<IReadOnlyList<Guid>> GetRunningInstanceIds(string processDefinitionId, Guid? afterId, int limit);

    /// <summary>How many instances of one process definition version are running, per the read model.</summary>
    Task<int> CountRunningInstances(string processDefinitionId);
    /// <summary>Lists pending user tasks using an explicit, normalized page request.</summary>
    Task<PagedResult<UserTaskResponse>> GetPendingUserTasks(string? assignee, string? candidateGroup, PageRequest page);
    Task<UserTaskResponse?> GetUserTask(Guid activityInstanceId);
    Task<bool> UserTaskExists(Guid activityInstanceId);
    Task<IReadOnlyList<UserTaskState>> GetActiveUserTasksForWorkflow(Guid workflowInstanceId);
    // Registered events for the admin /events page (#754): one page per section, ordered by
    // the table's key. search (case-sensitive substring) matches the message/signal name or
    // the process definition key; blank lists everything.
    Task<PagedResult<MessageStartEventRow>> GetMessageStartEvents(PageRequest page, string? search = null, CancellationToken ct = default);
    Task<PagedResult<SignalStartEventRow>> GetSignalStartEvents(PageRequest page, string? search = null, CancellationToken ct = default);
    /// <summary>Only listeners still registered (<c>IsRegistered</c>).</summary>
    Task<PagedResult<ConditionalStartEventRow>> GetConditionalStartEvents(PageRequest page, string? search = null, CancellationToken ct = default);
    Task<PagedResult<MessageSubscriptionRow>> GetActiveMessageSubscriptions(PageRequest page, string? search = null, CancellationToken ct = default);
    Task<PagedResult<SignalSubscriptionRow>> GetActiveSignalSubscriptions(PageRequest page, string? search = null, CancellationToken ct = default);

    /// <summary>Deployment requests (#900), newest first; all statuses when <paramref name="status"/> is null.</summary>
    Task<IReadOnlyList<DeploymentRequestSummary>> GetDeploymentRequests(DeploymentRequestStatus? status = null, int limit = 100);
    /// <summary>
    /// The versions of <paramref name="processDefinitionKeys"/> with a hash of each version's BPMN,
    /// newest first per key; only each key's latest version when <paramref name="latestOnly"/>.
    /// Unknown keys are left out.
    /// </summary>
    Task<IReadOnlyList<ProcessVersionFingerprint>> GetVersionFingerprints(
        IReadOnlyCollection<string> processDefinitionKeys, bool latestOnly);
    /// <summary>One deployment request with its BPMN XML, or <c>null</c>.</summary>
    Task<DeploymentRequestState?> GetDeploymentRequest(Guid requestId);
    /// <summary>
    /// The oldest open (Pending or Approved) deployment request for exactly <paramref name="bpmnXml"/>
    /// and <paramref name="deployDisabled"/>, or <c>null</c> (#1230). Same XML means same process key.
    /// </summary>
    Task<DeploymentRequestState?> FindOpenDeploymentRequest(string bpmnXml, bool deployDisabled);
}
