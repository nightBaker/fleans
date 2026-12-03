using System.Dynamic;

namespace Fleans.Application.Grains;

public interface IMessageCorrelationGrain : IGrainWithStringKey
{
    ValueTask Subscribe(Guid workflowInstanceId, string activityId, Guid hostActivityInstanceId);
    ValueTask Unsubscribe();

    /// <summary>
    /// Delivers a message to the subscriber. <paramref name="operationId"/> names the message: a
    /// repeat of a send whose delivery failed passes the same id (the send's idempotency key), so the
    /// instance acknowledges it instead of applying it twice if the failed attempt had applied it
    /// (#1155). <c>null</c> mints an id for this call, which covers only its own retries.
    /// </summary>
    ValueTask<bool> DeliverMessage(ExpandoObject variables, string? operationId = null);
}
