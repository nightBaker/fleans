using Fleans.Domain;

namespace Fleans.Application.QueryModels;

// Rows for the admin UI /events page, one paged query per section (#754).
// Never serialized across an Orleans grain boundary, so they are read through
// PagedResult's IReadOnlyList. If they ever flow through a grain call, switch
// to List<T> per CLAUDE.md (Orleans copier).

public record MessageStartEventRow(string MessageName, string ProcessDefinitionKey);

public record SignalStartEventRow(string SignalName, string ProcessDefinitionKey);

public record ConditionalStartEventRow(
    string ProcessDefinitionKey,
    string ActivityId,
    string ConditionExpression);

/// <param name="CorrelationKey">The key for display: a composite one reads <c>name=value&amp;…</c>.</param>
/// <param name="CorrelationValue">The canonical, escaped value (<see cref="MessageCorrelationValue"/>).</param>
/// <param name="BusinessId">The subscribing instance's business id (#1238).</param>
public record MessageSubscriptionRow(
    string MessageName,
    string CorrelationKey,
    Guid WorkflowInstanceId,
    string ActivityId,
    Guid ActivityInstanceId,
    string CorrelationValue = "",
    string? BusinessId = null)
{
    /// <summary>
    /// What a send names to reach this subscription, as the admin UI's Send does (#1238). A single
    /// key is sent as <c>CorrelationKey</c>. A composite one is sent as its named values, with the
    /// reserved <c>businessId</c> as the business id: the displayed <c>name=value&amp;…</c> as one
    /// key would never match it.
    /// </summary>
    public (string? CorrelationKey, Dictionary<string, string>? CorrelationKeys, string? BusinessId) SendTarget()
    {
        var pairs = MessageCorrelationValue.ParseComposite(CorrelationValue);
        if (pairs is null)
            return (CorrelationKey, null, null);

        var businessId = pairs
            .Where(p => p.Key == MessageCorrelationValue.BusinessIdName)
            .Select(p => p.Value)
            .FirstOrDefault();
        var keys = pairs
            .Where(p => p.Key != MessageCorrelationValue.BusinessIdName)
            .ToDictionary(p => p.Key, p => p.Value);
        return (null, keys, businessId);
    }
}

public record SignalSubscriptionRow(
    string SignalName,
    Guid WorkflowInstanceId,
    string ActivityId,
    Guid ActivityInstanceId);
