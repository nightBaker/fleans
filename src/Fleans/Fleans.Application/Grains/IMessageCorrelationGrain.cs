using System.Dynamic;

namespace Fleans.Application.Grains;

public interface IMessageCorrelationGrain : IGrainWithStringKey
{
    /// <param name="businessId">The subscribing instance's business id, which a send may require (#1238).</param>
    ValueTask Subscribe(Guid workflowInstanceId, string activityId, Guid hostActivityInstanceId,
        string? businessId = null);

    /// <summary>
    /// Removes the subscription of the listener <paramref name="hostActivityInstanceId"/> of
    /// <paramref name="workflowInstanceId"/> hosts. A no-op when the key holds no subscription or
    /// another subscriber's: a cleanup never removes a subscription that is not the caller's (#1258).
    /// </summary>
    ValueTask Unsubscribe(Guid workflowInstanceId, Guid hostActivityInstanceId);

    /// <summary>
    /// Delivers a message to the subscriber. <paramref name="operationId"/> names the message: a
    /// repeat of a send whose delivery failed passes the same id (the send's idempotency key), so the
    /// instance acknowledges it instead of applying it twice if the failed attempt had applied it
    /// (#1155). <c>null</c> mints an id for this call, which covers only its own retries.
    /// A non-null <paramref name="businessId"/> delivers only to a subscriber with that business id;
    /// any other gets <c>null</c>, as if there were no subscription (#1238).
    /// </summary>
    /// <returns>
    /// The id of the instance that holds the subscription and received the message (for a catch in a
    /// called process, that child instance), or <c>null</c> when nothing received it (#1250).
    /// </returns>
    ValueTask<Guid?> DeliverMessage(ExpandoObject variables, string? operationId = null, string? businessId = null);
}
