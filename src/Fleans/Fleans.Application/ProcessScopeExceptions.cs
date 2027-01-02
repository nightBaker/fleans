namespace Fleans.Application;

/// <summary>
/// The caller named a process outside their <see cref="ProcessScope"/> (#1269), whether or not it
/// exists. The API answers <c>403</c>.
/// </summary>
public sealed class ProcessOutsideScopeException(string processDefinitionKey)
    : Exception($"The caller has no role for process '{processDefinitionKey}'")
{
    public string ProcessDefinitionKey { get; } = processDefinitionKey;
}

/// <summary>
/// The caller, limited to some processes, named an id that is unknown or belongs to another process
/// (#1269): one exception for both, with the message of an unknown id, so the caller cannot tell them
/// apart. A <see cref="KeyNotFoundException"/>, so the API answers <c>404</c>.
/// </summary>
public sealed class IdOutsideScopeException(Guid id, string message) : KeyNotFoundException(message)
{
    public Guid Id { get; } = id;

    public static IdOutsideScopeException ForInstance(Guid id) => new(id, $"Workflow instance '{id}' not found.");
}
