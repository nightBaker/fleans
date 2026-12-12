using System.Text.RegularExpressions;
using Orleans;

namespace Fleans.Domain;

/// <summary>
/// A deployed, immutable version of a workflow definition, similar to a Camunda process definition.
/// </summary>
[GenerateSerializer]
public sealed partial class ProcessDefinition
{
    /// <summary>
    /// Extracts the process definition key from a composite ProcessDefinitionId.
    /// Format: {key}:{version}:{timestamp}[-{collisionSuffix}]
    /// The regex matches from the right: ":version:yyyyMMddTHHmmss.fffffffZ[-N]"
    /// </summary>
    public static string ExtractKeyFromId(string processDefinitionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processDefinitionId);

        var match = IdSuffixPattern().Match(processDefinitionId);
        if (!match.Success)
            throw new ArgumentException(
                $"Invalid ProcessDefinitionId format: '{processDefinitionId}'",
                nameof(processDefinitionId));

        return processDefinitionId[..match.Index];
    }

    /// <summary>
    /// The version part of a composite ProcessDefinitionId (format above), or <c>null</c> when
    /// <paramref name="processDefinitionId"/> is absent or not in that format.
    /// </summary>
    public static int? TryExtractVersionFromId(string? processDefinitionId)
    {
        if (string.IsNullOrWhiteSpace(processDefinitionId))
            return null;
        var match = IdSuffixPattern().Match(processDefinitionId);
        return match.Success && int.TryParse(match.Groups["version"].ValueSpan, out var version) ? version : null;
    }

    [GeneratedRegex(@":(?<version>\d+):\d{8}T\d{6}\.\d{7}Z(-\d+)?$")]
    private static partial Regex IdSuffixPattern();
    /// <summary>
    /// Unique identifier for a deployed definition (e.g. "&lt;key&gt;:&lt;version&gt;:&lt;timestamp&gt;").
    /// </summary>
    [Id(0)]
    public required string ProcessDefinitionId { get; init; }

    /// <summary>
    /// BPMN process id (Camunda "process definition key").
    /// </summary>
    [Id(1)]
    public required string ProcessDefinitionKey { get; init; }

    /// <summary>
    /// Monotonically increasing version per key (1,2,3...).
    /// </summary>
    [Id(2)]
    public required int Version { get; init; }

    [Id(3)]
    public required DateTimeOffset DeployedAt { get; init; }

    [Id(4)]
    public required WorkflowDefinition Workflow { get; init; }

    [Id(5)]
    public required string BpmnXml { get; init; }

    /// <summary>
    /// Concurrency token managed by the persistence layer (e.g. EF Core).
    /// Uses <c>set</c> instead of <c>init</c> because the store updates it after each write.
    /// </summary>
    [Id(6)]
    public string? ETag { get; set; }

    [Id(7)]
    public bool IsActive { get; private set; } = true;

    public void Disable()
    {
        IsActive = false;
    }

    public void Enable()
    {
        IsActive = true;
    }

    /// <summary>
    /// Copies relevant mutable state from a previous version of this process definition.
    /// Currently preserves the disabled state so that redeploying a disabled process
    /// does not silently re-enable it.
    /// </summary>
    public void InheritStateFrom(ProcessDefinition previousVersion)
    {
        if (!previousVersion.IsActive)
        {
            Disable();
        }
    }
}
