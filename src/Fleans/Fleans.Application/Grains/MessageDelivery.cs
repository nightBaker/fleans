using System.Dynamic;
using Fleans.Domain;

namespace Fleans.Application.Grains;

/// <summary>The correlated half of a message send, shared by the plain and the deduplicated path (#743).</summary>
internal static class MessageDelivery
{
    /// <summary>
    /// The canonical correlation values (<see cref="MessageCorrelationValue"/>) a send can match, most
    /// specific first (#1238):
    /// <list type="bullet">
    /// <item><paramref name="correlationKeys"/> with a <paramref name="businessId"/>: the composite of
    /// both (a subscription keyed by <c>businessId</c> and the variables), then, for two or more
    /// variables, their composite alone.</item>
    /// <item><paramref name="correlationKeys"/> alone: their composite. One entry alone is rejected:
    /// a one-variable subscription is keyed by the value only, so its name could not be checked; that
    /// send uses <paramref name="correlationKey"/>.</item>
    /// <item><paramref name="correlationKey"/>: its single value.</item>
    /// <item>Only a <paramref name="businessId"/>: the subscription keyed by <c>businessId</c> alone.</item>
    /// </list>
    /// Empty when the send names nothing to correlate by. Throws <see cref="ArgumentException"/>
    /// (HTTP 400) when both key forms are given, or <paramref name="correlationKeys"/> is empty, has
    /// a blank name or value, names <c>businessId</c> (that one comes only from
    /// <paramref name="businessId"/>, so a caller's verified business id cannot be overridden), or has
    /// one entry and no <paramref name="businessId"/>.
    /// </summary>
    public static List<string> CorrelationValues(
        string? correlationKey, IReadOnlyDictionary<string, string>? correlationKeys, string? businessId)
    {
        if (correlationKeys is not null)
        {
            if (!string.IsNullOrWhiteSpace(correlationKey))
                throw new ArgumentException("Give either CorrelationKey or CorrelationKeys, not both.", nameof(correlationKeys));
            if (correlationKeys.Count == 0)
                throw new ArgumentException("CorrelationKeys must not be empty when provided.", nameof(correlationKeys));
            if (correlationKeys.ContainsKey(MessageCorrelationValue.BusinessIdName))
                throw new ArgumentException(
                    $"CorrelationKeys must not contain '{MessageCorrelationValue.BusinessIdName}'; pass it as BusinessId.",
                    nameof(correlationKeys));

            if (correlationKeys.Count == 1 && businessId is null)
                throw new ArgumentException(
                    "CorrelationKeys with one entry needs a BusinessId (a key of businessId and that variable); " +
                    "for a one-variable key, send CorrelationKey.", nameof(correlationKeys));

            // The text the subscription built from its variables (#1266).
            var variables = correlationKeys
                .Select(k => KeyValuePair.Create(k.Key, MessageCorrelationValue.TextOf(k.Value)))
                .ToList();

            // Every value names its variables, so a name the subscription does not list never matches.
            var values = new List<string>();
            if (businessId is not null)
                values.Add(MessageCorrelationValue.Composite(variables.Append(KeyValuePair.Create(
                    MessageCorrelationValue.BusinessIdName, MessageCorrelationValue.TextOf(businessId)))));
            if (variables.Count > 1)
                values.Add(MessageCorrelationValue.Composite(variables));
            return values;
        }

        // A subscription keyed by businessId alone is reached by either form, so every value of a
        // key, the business id included, gets its text the same way.
        var single = !string.IsNullOrWhiteSpace(correlationKey) ? correlationKey : businessId;
        return single is null ? [] : [MessageCorrelationValue.Single(MessageCorrelationValue.TextOf(single))];
    }

    /// <summary>
    /// Delivers <paramref name="variables"/> to the running instance subscribed to
    /// <paramref name="messageName"/> + the first of <paramref name="correlationValues"/> that has a
    /// subscriber. With a <paramref name="businessId"/> only a subscriber of that business id
    /// receives it (#1238), and only one whose process is in <paramref name="scope"/> (#1269). Returns the instance that received it (#1250), or <c>null</c>
    /// when nothing matches; a value over the key length limit can
    /// have no subscriber, so it is skipped. <paramref name="operationId"/> names the send for
    /// <see cref="IMessageCorrelationGrain.DeliverMessage"/> (#1155).
    /// </summary>
    public static async Task<MessageReceiver?> TryCorrelate(
        IGrainFactory grainFactory, string messageName, IReadOnlyList<string> correlationValues,
        string? businessId, ExpandoObject variables, ProcessScope scope, string? operationId = null)
    {
        foreach (var value in correlationValues)
        {
            var grainKey = MessageCorrelationKey.TryBuildForValue(messageName, value);
            if (grainKey is null)
                continue;

            var receiver = await grainFactory.GetGrain<IMessageCorrelationGrain>(grainKey)
                .DeliverMessage(variables, scope, operationId, businessId);
            if (receiver is not null)
                return receiver;
        }

        return null;
    }
}

/// <summary>
/// The key of a <see cref="IMessageDeduplicationGrain"/>: message name + the caller's idempotency
/// key, in the format of <see cref="MessageCorrelationKey"/> (escaped key, same length limit).
/// </summary>
public static class MessageDeduplicationKey
{
    /// <summary>Throws <see cref="ArgumentException"/> (HTTP 400 at the API) for a blank or over-long key.</summary>
    public static string Build(string messageName, string idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new ArgumentException("IdempotencyKey must not be empty or whitespace when provided.", nameof(idempotencyKey));

        return MessageCorrelationKey.TryBuild(messageName, idempotencyKey) ?? throw new ArgumentException(
            $"The message name plus the escaped IdempotencyKey is longer than {MessageCorrelationKey.MaxLength} characters.",
            nameof(idempotencyKey));
    }

    /// <summary>The message name of a key produced by <see cref="Build"/>.</summary>
    public static string MessageNameOf(string key) => MessageCorrelationKey.Parse(key).MessageName;
}
