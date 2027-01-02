using System.Dynamic;
using Fleans.Application.Grains;
using Fleans.Application.StartEvents;

namespace Fleans.Application.Tests;

/// <summary>
/// The writes without a process scope, for the tests that are not about scopes (#1269):
/// each passes <see cref="ProcessScope.All"/>.
/// </summary>
internal static class UnscopedTestExtensions
{
    public static Task<Guid> StartWorkflow(this IWorkflowCommandService commands,
        string workflowId, ExpandoObject? initialVariables = null, string? businessId = null) =>
        commands.StartWorkflow(workflowId, ProcessScope.All, initialVariables, businessId);

    public static Task<Guid> StartWorkflowByProcessDefinitionId(this IWorkflowCommandService commands,
        string processDefinitionId, string? businessId = null, ExpandoObject? initialVariables = null) =>
        commands.StartWorkflowByProcessDefinitionId(processDefinitionId, ProcessScope.All, businessId, initialVariables);

    public static Task CompleteActivity(this IWorkflowCommandService commands,
        Guid workflowInstanceId, string activityId, ExpandoObject variables) =>
        commands.CompleteActivity(workflowInstanceId, activityId, variables, ProcessScope.All);

    public static Task CompleteActivity(this IWorkflowCommandService commands,
        Guid workflowInstanceId, string activityId, Guid activityInstanceId, ExpandoObject variables) =>
        commands.CompleteActivity(workflowInstanceId, activityId, activityInstanceId, variables, ProcessScope.All);

    public static Task FailActivity(this IWorkflowCommandService commands, Guid workflowInstanceId, string activityId,
        Guid activityInstanceId, string errorCode, string errorMessage, ExpandoObject? variables) =>
        commands.FailActivity(workflowInstanceId, activityId, activityInstanceId, errorCode, errorMessage, variables, ProcessScope.All);

    public static Task<SendMessageResult> SendMessage(this IWorkflowCommandService commands,
        string messageName, string? correlationKey, ExpandoObject variables,
        string? businessId = null, string? idempotencyKey = null,
        IReadOnlyDictionary<string, string>? correlationKeys = null) =>
        commands.SendMessage(messageName, correlationKey, variables, ProcessScope.All, businessId, idempotencyKey, correlationKeys);

    public static Task<SendSignalResult> SendSignal(this IWorkflowCommandService commands, string signalName) =>
        commands.SendSignal(signalName, ProcessScope.All);

    public static Task<List<Guid>> StartByMessage(this StartEventLauncher launcher,
        string messageName, ExpandoObject variables, string? businessId = null) =>
        launcher.StartByMessage(messageName, variables, ProcessScope.All, businessId);

    public static Task<List<Guid>> StartBySignal(this StartEventLauncher launcher, string signalName) =>
        launcher.StartBySignal(signalName, ProcessScope.All);

    public static Task<EvaluateConditionsResult> StartByConditions(this StartEventLauncher launcher,
        string? workflowId, ExpandoObject variables) =>
        launcher.StartByConditions(workflowId, variables, ProcessScope.All);

    public static ValueTask<MessageReceiver?> DeliverMessage(this IMessageCorrelationGrain correlation,
        ExpandoObject variables, string? operationId = null, string? businessId = null) =>
        correlation.DeliverMessage(variables, ProcessScope.All, operationId, businessId);
}
