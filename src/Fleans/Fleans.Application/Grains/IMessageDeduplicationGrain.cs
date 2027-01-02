using System.Dynamic;

namespace Fleans.Application.Grains;

/// <summary>
/// One message name + idempotency key (<see cref="MessageDeduplicationKey"/>, #743). Activated only
/// for sends that carry an idempotency key; a send without one never touches it.
/// </summary>
public interface IMessageDeduplicationGrain : IGrainWithStringKey
{
    /// <summary>
    /// Sends the message once: correlates it to a running instance, or else starts the processes
    /// with a matching message start event — unless a send with this key already did, in which case
    /// it returns that send's outcome and does nothing. Calls for one key run one at a time.
    /// </summary>
    /// <param name="correlationValues">The canonical values the send can correlate by, most specific
    /// first (<c>MessageDelivery.CorrelationValues</c>, #1238).</param>
    /// <param name="scope">The processes the sender may reach (#1269). When the recorded send touched
    /// one outside them, this throws <see cref="InvalidOperationException"/> (HTTP 409) instead of
    /// returning its instance ids.</param>
    Task<SendMessageResult> Send(List<string> correlationValues, ExpandoObject variables, string? businessId, ProcessScope scope);
}
