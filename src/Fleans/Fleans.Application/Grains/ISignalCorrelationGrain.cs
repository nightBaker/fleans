using Fleans.Domain.Events;

namespace Fleans.Application.Grains;

/// <summary>
/// One bucket of a signal name's subscriptions: integer key = bucket
/// (<see cref="SignalCorrelationOptions.BucketFor(Guid)"/> of the workflow instance id),
/// key extension = signal name. Address it through
/// <see cref="SignalCorrelationGrainFactoryExtensions"/>, never with a hand-picked bucket.
/// </summary>
public interface ISignalCorrelationGrain : IGrainWithIntegerCompoundKey
{
    /// <param name="processDefinitionKey">The subscribing instance's process (#1269).</param>
    ValueTask Subscribe(Guid workflowInstanceId, string activityId, Guid hostActivityInstanceId, string processDefinitionKey);
    ValueTask Unsubscribe(Guid workflowInstanceId, string activityId, Guid hostActivityInstanceId);

    /// <summary>
    /// Delivers to the subscribers of this bucket whose process is in <paramref name="scope"/>
    /// (#1269) and returns how many; the others keep waiting.
    /// </summary>
    ValueTask<int> BroadcastSignal(ProcessScope scope);

    /// <summary>
    /// Puts back the subscriptions of streamed deliveries that failed transiently, so they receive
    /// the next broadcast (#742, #976). A key subscribed again in the meantime keeps its new row.
    /// </summary>
    ValueTask RestoreSubscriptions(List<SignalDeliveryItem> items);
}
