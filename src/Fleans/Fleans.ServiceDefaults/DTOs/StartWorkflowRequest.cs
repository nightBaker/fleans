namespace Fleans.ServiceDefaults.DTOs;

/// <param name="WorkflowId">The process key: starts its latest version. Send this or
/// <paramref name="ProcessDefinitionId"/>, not both.</param>
/// <param name="BusinessId">Optional business identifier (an order number, a contract id),
/// immutable for the instance's lifetime; at most 256 characters (#824).</param>
/// <param name="ProcessDefinitionId">One version of a process (<c>{key}:{version}:{timestamp}</c>):
/// starts exactly that version, even when a newer one is deployed (#1239).</param>
public record StartWorkflowRequest(
    string? WorkflowId,
    Dictionary<string, object?>? Variables = null,
    string? BusinessId = null,
    string? ProcessDefinitionId = null);
