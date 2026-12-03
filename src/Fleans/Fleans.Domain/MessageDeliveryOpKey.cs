namespace Fleans.Domain;

/// <summary>
/// The dedup-ledger key of a correlated message delivery (#1155):
/// <c>message:{host}:{activityId}:{operationId}</c>. A send retries its delivery only within one
/// call, so only the latest delivery to a subscription can still be retried: recording one
/// replaces the subscription's earlier key, which keeps the ledger at one key per subscription
/// instead of one per message.
/// </summary>
public static class MessageDeliveryOpKey
{
    private const string Prefix = "message:";

    public static string Build(Guid hostActivityInstanceId, string activityId, Guid operationId)
        => $"{Prefix}{hostActivityInstanceId:N}:{activityId}:{operationId:N}";

    /// <summary>The part shared by every delivery to one subscription; <c>null</c> for another op kind.</summary>
    public static string? SubscriptionPrefixOf(string opKey)
        => opKey.StartsWith(Prefix, StringComparison.Ordinal)
            ? opKey[..(opKey.LastIndexOf(':') + 1)]
            : null;
}
