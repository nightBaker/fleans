using System.Dynamic;

namespace Fleans.ServiceDefaults.DTOs;

/// <param name="BusinessId">Optional business identifier. A running instance receives the message only
/// if it has this business id (#1238): one with another, or none, counts as no subscription, so the
/// send goes on to message start events (404 when none matches).
/// Also the business id of instances this message <em>starts</em> (message start events, #824), and the
/// value of the reserved correlation key name <c>businessId</c>.</param>
/// <param name="CorrelationKeys">Optional named correlation values, for a message whose
/// <c>correlationKey</c> lists several variable names (<c>= businessId, signActionId</c>, #1238): one
/// entry per name except <c>businessId</c>, which comes from <paramref name="BusinessId"/>. Exclusive
/// with <paramref name="CorrelationKey"/>; one entry needs <paramref name="BusinessId"/>.</param>
/// <param name="IdempotencyKey">Optional key that makes the send safe to retry (#743): a repeat with
/// the same message name and key within 24 hours does nothing and returns the first send's outcome —
/// the same <c>WorkflowInstanceIds</c>, or <c>Delivered</c> for a correlated delivery.</param>
public record SendMessageRequest(
    string MessageName,
    string? CorrelationKey,
    ExpandoObject? Variables,
    string? BusinessId = null,
    string? IdempotencyKey = null,
    Dictionary<string, string>? CorrelationKeys = null);
