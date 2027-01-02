using Fleans.Application.Bpmn;
using Fleans.Application.Deployments;
using Fleans.Application.Grains;
using Fleans.Application.QueryModels;
using Fleans.Application.StartEvents;
using Fleans.Domain;
using Fleans.Domain.Errors;
using Fleans.Domain.States;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Dynamic;

namespace Fleans.Application;

public partial class WorkflowCommandService : IWorkflowCommandService
{
    private readonly IGrainFactory _grainFactory;
    private readonly ILogger<WorkflowCommandService> _logger;
    private readonly DeploymentApprovalOptions _deploymentApprovals;
    private readonly SignalCorrelationOptions _signals;
    private readonly StartEventLauncher _startEvents;
    private readonly IWorkflowQueryService _queries;
    private readonly IBpmnConverter _bpmnConverter;

    public WorkflowCommandService(IGrainFactory grainFactory, ILogger<WorkflowCommandService> logger,
        IOptions<DeploymentApprovalOptions> deploymentApprovals, IOptions<SignalCorrelationOptions> signals,
        StartEventLauncher startEvents, IWorkflowQueryService queries, IBpmnConverter bpmnConverter)
    {
        _bpmnConverter = bpmnConverter;
        _queries = queries;
        _grainFactory = grainFactory;
        _logger = logger;
        _deploymentApprovals = deploymentApprovals.Value;
        _signals = signals.Value;
        _startEvents = startEvents;
    }

    public async Task<Guid> StartWorkflow(string workflowId, ProcessScope scope, ExpandoObject? initialVariables = null, string? businessId = null)
    {
        LogStartingWorkflow(workflowId);
        // Fail fast: a bad id is a 400 before any definition lookup (404/409) or grain activation.
        BusinessIdRules.Validate(businessId);

        scope.Require(workflowId);
        var processGrain = _grainFactory.GetGrain<IProcessDefinitionGrain>(workflowId);
        var definition = await processGrain.GetStartableDefinition()
            ?? throw new ProcessDisabledException(workflowId);

        return await StartInstance(definition, initialVariables, businessId);
    }

    public async Task<Guid> StartWorkflowByProcessDefinitionId(string processDefinitionId, ProcessScope scope, string? businessId = null, ExpandoObject? initialVariables = null)
    {
        LogStartingWorkflowByDefinition(processDefinitionId);
        // Fail fast: a bad id is a 400 before any definition lookup (404/409) or grain activation.
        BusinessIdRules.Validate(businessId);

        var key = ProcessDefinition.ExtractKeyFromId(processDefinitionId);
        scope.Require(key);
        var processGrain = _grainFactory.GetGrain<IProcessDefinitionGrain>(key);
        var definition = await processGrain.GetStartableDefinition(processDefinitionId)
            ?? throw new ProcessDisabledException(key);

        return await StartInstance(definition, initialVariables, businessId);
    }

    /// <summary>One grain call and one journal append per start (#863).</summary>
    private async Task<Guid> StartInstance(IWorkflowDefinition definition, ExpandoObject? initialVariables, string? businessId)
    {
        // Time-ordered (v7), so new rows go to the end of the journal's and the read model's indexes.
        // The journal is sharded by its hash (docs/conventions/invariants.md, #879).
        var instanceId = Guid.CreateVersion7();
        try
        {
            await _grainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId)
                .StartWorkflow(definition, businessId: businessId, variables: initialVariables);
        }
        catch (TimeoutException ex)
        {
            // The grain keeps running its first turn after the call times out (#1040).
            LogStartOutcomeUnknown(instanceId);
            throw new StartOutcomeUnknownException(instanceId, ex);
        }
        return instanceId;
    }

    public async Task CompleteActivity(Guid workflowInstanceId, string activityId, ExpandoObject variables, ProcessScope scope)
    {
        await RequireInstanceInScope(workflowInstanceId, scope);
        LogCompletingActivity(workflowInstanceId, activityId);

        await _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId)
                     .CompleteActivity(activityId, variables);
    }

    public async Task CompleteActivity(Guid workflowInstanceId, string activityId, Guid activityInstanceId, ExpandoObject variables, ProcessScope scope)
    {
        await RequireInstanceInScope(workflowInstanceId, scope);
        LogCompletingActivityInstance(workflowInstanceId, activityId, activityInstanceId);

        await _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId)
                     .CompleteActivity(activityId, activityInstanceId, variables);
    }

    public async Task FailActivity(Guid workflowInstanceId, string activityId, Guid activityInstanceId,
        string errorCode, string errorMessage, ExpandoObject? variables, ProcessScope scope)
    {
        await RequireInstanceInScope(workflowInstanceId, scope);
        LogFailingActivityInstance(workflowInstanceId, activityId, activityInstanceId, errorCode);

        await _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId)
                     .FailActivity(activityId, activityInstanceId,
                         new CustomTaskFailedActivityException(errorCode, errorMessage), variables);
    }

    private async Task RequireInstanceInScope(Guid workflowInstanceId, ProcessScope scope)
    {
        if (!await _queries.IsInstanceInScope(workflowInstanceId, scope))
            throw IdOutsideScopeException.ForInstance(workflowInstanceId);
    }

    public async Task<ExpandoObject?> GetActiveActivityVariables(
        Guid workflowInstanceId, Guid activityInstanceId, ProcessScope scope) =>
        await _queries.IsInstanceInScope(workflowInstanceId, scope)
            ? await _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId)
                .GetActiveActivityVariables(activityInstanceId)
            : null;

    public async Task<ProcessDefinitionSummary> DeployWorkflow(WorkflowDefinition workflow, string bpmnXml, ProcessScope scope)
    {
        scope.Require(workflow.WorkflowId);
        if (_deploymentApprovals.RequiredApprovals > 0)
            throw new DeploymentApprovalRequiredException(_deploymentApprovals.RequiredApprovals);

        LogDeployingWorkflow(workflow.WorkflowId);

        var processGrain = _grainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId);
        return await processGrain.DeployVersion(workflow, bpmnXml);
    }

    [LoggerMessage(EventId = 7023, Level = LogLevel.Warning,
        Message = "Start of workflow instance {WorkflowInstanceId} timed out; it may still be starting")]
    private partial void LogStartOutcomeUnknown(Guid workflowInstanceId);

    [LoggerMessage(EventId = 7000, Level = LogLevel.Information, Message = "Starting workflow {WorkflowId}")]
    private partial void LogStartingWorkflow(string workflowId);

    [LoggerMessage(EventId = 7001, Level = LogLevel.Information, Message = "Starting workflow by process definition {ProcessDefinitionId}")]
    private partial void LogStartingWorkflowByDefinition(string processDefinitionId);

    [LoggerMessage(EventId = 7002, Level = LogLevel.Information, Message = "Completing activity {ActivityId} for workflow instance {WorkflowInstanceId}")]
    private partial void LogCompletingActivity(Guid workflowInstanceId, string activityId);

    [LoggerMessage(EventId = 7021, Level = LogLevel.Information, Message = "Completing activity {ActivityId} ({ActivityInstanceId}) for workflow instance {WorkflowInstanceId}")]
    private partial void LogCompletingActivityInstance(Guid workflowInstanceId, string activityId, Guid activityInstanceId);

    [LoggerMessage(EventId = 7022, Level = LogLevel.Information, Message = "Failing activity {ActivityId} ({ActivityInstanceId}) for workflow instance {WorkflowInstanceId} with error {ErrorCode}")]
    private partial void LogFailingActivityInstance(Guid workflowInstanceId, string activityId, Guid activityInstanceId, string errorCode);

    public async Task<SendMessageResult> SendMessage(string messageName, string? correlationKey, ExpandoObject variables, ProcessScope scope,
        string? businessId = null, string? idempotencyKey = null,
        IReadOnlyDictionary<string, string>? correlationKeys = null)
    {
        LogSendingMessage(messageName, correlationKey);
        // Validated here too: a correlated delivery below never reaches a start event.
        BusinessIdRules.Validate(businessId);
        var correlationValues = MessageDelivery.CorrelationValues(correlationKey, correlationKeys, businessId);

        // With an idempotency key the whole send runs once, in the grain of that key (#743). Without
        // one no grain per key is on the path.
        if (idempotencyKey is not null)
        {
            var deduplicationKey = MessageDeduplicationKey.Build(messageName, idempotencyKey);
            return await _grainFactory.GetGrain<IMessageDeduplicationGrain>(deduplicationKey)
                .Send(correlationValues, variables, businessId, scope);
        }

        // Correlation-based delivery first, when the send names something to correlate by. A business
        // id restricts it to an instance with that business id (#1238).
        if (await MessageDelivery.TryCorrelate(_grainFactory, messageName, correlationValues, businessId, variables, scope)
            is { } receiver)
            return SendMessageResult.CorrelatedTo(receiver.WorkflowInstanceId);

        // Fallthrough: message start events, which give the instances they create the businessId (#824).
        var instanceIds = await _startEvents.StartByMessage(messageName, variables, scope, businessId);

        if (instanceIds.Count > 0)
            return new SendMessageResult(Delivered: true, WorkflowInstanceIds: instanceIds);

        return new SendMessageResult(Delivered: false);
    }

    [LoggerMessage(EventId = 7003, Level = LogLevel.Information, Message = "Deploying workflow {WorkflowId}")]
    private partial void LogDeployingWorkflow(string workflowId);

    [LoggerMessage(EventId = 7004, Level = LogLevel.Information, Message = "Sending message '{MessageName}' with correlation key '{CorrelationKey}'")]
    private partial void LogSendingMessage(string messageName, string? correlationKey);

    public async Task<SendSignalResult> SendSignal(string signalName, ProcessScope scope)
    {
        LogSendingSignal(signalName);

        int deliveredCount = 0;
        List<Guid>? instanceIds = null;
        List<string>? errors = null;

        // Fan-out: broadcast to running instances AND create new instances
        // Both always execute independently
        // Fans out to every bucket; the buckets that answered still count when some fail.
        var broadcast = await _grainFactory.BroadcastSignal(signalName, _signals, scope);
        deliveredCount = broadcast.DeliveredCount;
        if (broadcast.Failure is not null)
        {
            LogSignalBroadcastFailed(signalName, broadcast.Failure);
            errors ??= [];
            errors.Add($"Broadcast failed in {broadcast.FailedBucketCount} of {_signals.BucketCount} buckets: "
                + broadcast.Failure.InnerExceptions[0].Message);
        }

        try
        {
            instanceIds = await _startEvents.StartBySignal(signalName, scope);
            if (instanceIds.Count == 0)
                instanceIds = null;
        }
        catch (Exception ex)
        {
            LogSignalStartEventFireFailed(signalName, ex);
            errors ??= [];
            errors.Add($"Start event failed: {ex.Message}");
        }

        return new SendSignalResult(deliveredCount, instanceIds, errors);
    }

    [LoggerMessage(EventId = 7005, Level = LogLevel.Information, Message = "Sending signal '{SignalName}'")]
    private partial void LogSendingSignal(string signalName);

    [LoggerMessage(EventId = 7006, Level = LogLevel.Error, Message = "Failed to broadcast signal '{SignalName}' to running instances")]
    private partial void LogSignalBroadcastFailed(string signalName, Exception ex);

    [LoggerMessage(EventId = 7007, Level = LogLevel.Error, Message = "Failed to fire signal start event for '{SignalName}'")]
    private partial void LogSignalStartEventFireFailed(string signalName, Exception ex);

    public async Task ClaimUserTask(Guid workflowInstanceId, Guid activityInstanceId, string userId, IReadOnlyList<string> userGroups)
    {
        LogClaimingUserTask(workflowInstanceId, activityInstanceId, userId);
        var grain = _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId);
        await grain.ClaimUserTask(activityInstanceId, userId, userGroups);
    }

    public async Task UnclaimUserTask(Guid workflowInstanceId, Guid activityInstanceId)
    {
        LogUnclaimingUserTask(workflowInstanceId, activityInstanceId);
        var grain = _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId);
        await grain.UnclaimUserTask(activityInstanceId);
    }

    public async Task CompleteUserTask(Guid workflowInstanceId, Guid activityInstanceId, string userId, ExpandoObject variables)
    {
        LogCompletingUserTask(workflowInstanceId, activityInstanceId, userId);
        var grain = _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId);
        await grain.CompleteUserTask(activityInstanceId, userId, variables);
    }

    public async Task FailUserTask(Guid workflowInstanceId, Guid activityInstanceId, string errorCode, string errorMessage)
    {
        LogFailingUserTask(workflowInstanceId, activityInstanceId, errorCode);
        var grain = _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId);
        await grain.FailUserTask(activityInstanceId, errorCode, errorMessage);
    }

    public async Task CancelUserTask(Guid workflowInstanceId, Guid activityInstanceId, string? reason)
    {
        LogCancellingUserTask(workflowInstanceId, activityInstanceId);
        var grain = _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId);
        await grain.CancelUserTask(activityInstanceId, reason);
    }

    public async Task<ProcessDefinitionSummary> DisableProcess(string processDefinitionKey, ProcessScope scope)
    {
        scope.Require(processDefinitionKey);
        LogDisablingProcess(processDefinitionKey);
        var processGrain = _grainFactory.GetGrain<IProcessDefinitionGrain>(processDefinitionKey);
        return await processGrain.Disable();
    }

    public async Task<ProcessDefinitionSummary> EnableProcess(string processDefinitionKey, ProcessScope scope)
    {
        scope.Require(processDefinitionKey);
        LogEnablingProcess(processDefinitionKey);
        var processGrain = _grainFactory.GetGrain<IProcessDefinitionGrain>(processDefinitionKey);
        return await processGrain.Enable();
    }

    [LoggerMessage(EventId = 7008, Level = LogLevel.Information,
        Message = "Claiming user task: WorkflowInstanceId={WorkflowInstanceId}, ActivityInstanceId={ActivityInstanceId}, UserId={UserId}")]
    private partial void LogClaimingUserTask(Guid workflowInstanceId, Guid activityInstanceId, string userId);

    [LoggerMessage(EventId = 7009, Level = LogLevel.Information,
        Message = "Unclaiming user task: WorkflowInstanceId={WorkflowInstanceId}, ActivityInstanceId={ActivityInstanceId}")]
    private partial void LogUnclaimingUserTask(Guid workflowInstanceId, Guid activityInstanceId);

    [LoggerMessage(EventId = 7010, Level = LogLevel.Information,
        Message = "Completing user task: WorkflowInstanceId={WorkflowInstanceId}, ActivityInstanceId={ActivityInstanceId}, UserId={UserId}")]
    private partial void LogCompletingUserTask(Guid workflowInstanceId, Guid activityInstanceId, string userId);

    [LoggerMessage(EventId = 7015, Level = LogLevel.Information,
        Message = "Failing user task: WorkflowInstanceId={WorkflowInstanceId}, ActivityInstanceId={ActivityInstanceId}, ErrorCode={ErrorCode}")]
    private partial void LogFailingUserTask(Guid workflowInstanceId, Guid activityInstanceId, string errorCode);

    [LoggerMessage(EventId = 7016, Level = LogLevel.Information,
        Message = "Cancelling user task: WorkflowInstanceId={WorkflowInstanceId}, ActivityInstanceId={ActivityInstanceId}")]
    private partial void LogCancellingUserTask(Guid workflowInstanceId, Guid activityInstanceId);

    public async Task<EvaluateConditionsResult> EvaluateConditions(string? workflowId, ExpandoObject variables, ProcessScope scope)
    {
        if (!string.IsNullOrWhiteSpace(workflowId))
            scope.Require(workflowId);
        LogEvaluatingConditions(workflowId);
        return await _startEvents.StartByConditions(workflowId, variables, scope);
    }

    [LoggerMessage(EventId = 7013, Level = LogLevel.Information, Message = "Evaluating conditional start events (workflowId={WorkflowId})")]
    private partial void LogEvaluatingConditions(string? workflowId);

    public async Task<DeploymentSubmission> SubmitDeployment(string bpmnXml, string requestedBy, string? comment, bool deployDisabled, ProcessScope scope)
    {
        // Before the lookup of an open request, which would name another team's. The request grain
        // parses the XML again, so a caller with a global role pays for one parse, as before.
        if (!scope.IsAll)
            scope.Require(await ProcessKeyOf(bpmnXml));

        // Idempotent (#1230): a sync applying one commit before it is approved finds its own request.
        // Two submits racing past this check can both create one; GitOps runs don't overlap.
        if (!string.IsNullOrWhiteSpace(bpmnXml)
            && await _queries.FindOpenDeploymentRequest(bpmnXml, deployDisabled) is { } open)
        {
            LogDeploymentAlreadyOpen(open.Id, open.ProcessDefinitionKey, requestedBy);
            return new DeploymentSubmission(open, AlreadyOpen: true);
        }

        var requestId = Guid.NewGuid();
        LogSubmittingDeployment(requestId, requestedBy);
        var submitted = await _grainFactory.GetGrain<IDeploymentRequestGrain>(requestId)
            .Submit(bpmnXml, requestedBy, comment, _deploymentApprovals.RequiredApprovals, deployDisabled,
                _deploymentApprovals.ReviewerGroups.ToList());
        return new DeploymentSubmission(submitted, AlreadyOpen: false);
    }

    private async Task<string> ProcessKeyOf(string bpmnXml)
    {
        if (string.IsNullOrWhiteSpace(bpmnXml))
            throw new ArgumentException("BpmnXml is required.", nameof(bpmnXml));
        try
        {
            return (await _bpmnConverter.ConvertFromXmlAsync(bpmnXml)).WorkflowId;
        }
        catch (Exception ex) when (ex is not ArgumentException)
        {
            throw new ArgumentException($"Invalid BPMN: {ex.Message}", nameof(bpmnXml), ex);
        }
    }

    public async Task<DeploymentRequestState> ApproveDeployment(Guid requestId, string userId, IReadOnlyList<string> userGroups, string? comment, ProcessScope scope) =>
        await (await DeploymentInScope(requestId, scope)).Approve(userId, userGroups.ToList(), comment);

    public async Task<DeploymentRequestState> RejectDeployment(Guid requestId, string userId, IReadOnlyList<string> userGroups, string reason, ProcessScope scope) =>
        await (await DeploymentInScope(requestId, scope)).Reject(userId, userGroups.ToList(), reason);

    public async Task<DeploymentRequestState> WithdrawDeployment(Guid requestId, string userId, ProcessScope scope) =>
        await (await DeploymentInScope(requestId, scope)).Withdraw(userId);

    public async Task<DeploymentRequestState> RetryDeployment(Guid requestId, ProcessScope scope) =>
        await (await DeploymentInScope(requestId, scope)).RetryDeployment();

    private async Task<IDeploymentRequestGrain> DeploymentInScope(Guid requestId, ProcessScope scope)
    {
        if (!scope.IsAll && await _queries.GetDeploymentRequest(requestId, scope) is null)
            throw new IdOutsideScopeException(requestId, "Deployment request not found.");
        return _grainFactory.GetGrain<IDeploymentRequestGrain>(requestId);
    }

    [LoggerMessage(EventId = 7011, Level = LogLevel.Information, Message = "Disabling process {ProcessDefinitionKey}")]
    private partial void LogDisablingProcess(string processDefinitionKey);

    [LoggerMessage(EventId = 7012, Level = LogLevel.Information, Message = "Enabling process {ProcessDefinitionKey}")]
    private partial void LogEnablingProcess(string processDefinitionKey);

    [LoggerMessage(EventId = 7020, Level = LogLevel.Information, Message = "Submitting deployment request {RequestId} by {RequestedBy}")]
    private partial void LogSubmittingDeployment(Guid requestId, string requestedBy);

    [LoggerMessage(EventId = 7024, Level = LogLevel.Information, Message = "Deployment request {RequestId} for {ProcessDefinitionKey} already holds this BPMN; returned it to {RequestedBy} instead of a new request")]
    private partial void LogDeploymentAlreadyOpen(Guid requestId, string processDefinitionKey, string requestedBy);
}
