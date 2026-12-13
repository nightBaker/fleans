using Orleans;

namespace Fleans.Application.QueryModels;

/// <param name="Unchanged">True when a deploy found the same BPMN XML as the latest version and returned
/// that version instead of creating a new one (#1230).</param>
[GenerateSerializer]
public sealed record ProcessDefinitionSummary(
    [property: Id(0)] string ProcessDefinitionId,
    [property: Id(1)] string ProcessDefinitionKey,
    [property: Id(2)] int Version,
    [property: Id(3)] DateTimeOffset DeployedAt,
    [property: Id(4)] int ActivitiesCount,
    [property: Id(5)] int SequenceFlowsCount,
    [property: Id(6)] bool IsActive = true,
    [property: Id(7)] List<string>? Warnings = null,
    [property: Id(8)] bool Unchanged = false);
