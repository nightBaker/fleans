namespace Fleans.Application;

/// <summary>
/// The processes one operation of a caller may touch (#1269): all of them, or those with one of
/// <paramref name="Keys"/> or a key starting with one of <paramref name="Prefixes"/>. Keys compare
/// ordinally (case-sensitive). Design: <c>docs/plans/2026-12-25-process-scoped-roles-design.md</c>.
/// </summary>
[GenerateSerializer]
public sealed record ProcessScope(
    [property: Id(0)] bool IsAll,
    [property: Id(1)] List<string> Keys,
    [property: Id(2)] List<string> Prefixes)
{
    /// <summary>Every process: a global role, or a call the engine makes itself.</summary>
    public static ProcessScope All { get; } = new(true, [], []);

    /// <summary>No process.</summary>
    public static ProcessScope None { get; } = new(false, [], []);

    /// <summary>True when no process can be in the scope.</summary>
    public bool IsNone => !IsAll && Keys.Count == 0 && Prefixes.Count == 0;

    public bool Contains(string processDefinitionKey) =>
        IsAll
        || Keys.Contains(processDefinitionKey, StringComparer.Ordinal)
        || Prefixes.Any(prefix => processDefinitionKey.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>Throws <see cref="ProcessOutsideScopeException"/> for a process outside the scope.</summary>
    public void Require(string processDefinitionKey)
    {
        if (!Contains(processDefinitionKey))
            throw new ProcessOutsideScopeException(processDefinitionKey);
    }
}
