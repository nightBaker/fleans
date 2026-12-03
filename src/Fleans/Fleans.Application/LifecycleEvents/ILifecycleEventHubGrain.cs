using Orleans.Concurrency;

namespace Fleans.Application.LifecycleEvents;

/// <summary>
/// One open lifecycle-event subscription, as seen from the engine: an Orleans observer that the
/// gRPC service creates for each <c>Subscribe</c> stream. The silos' <see cref="LifecycleEventFanout"/>
/// calls it; the service writes the events to the stream.
/// </summary>
public interface ILifecycleEventSubscriber : IGrainObserver
{
    /// <summary>
    /// Queues <paramref name="events"/> (one instance's batch, in journal order) on the stream.
    /// One-way: a slow or gone subscriber never holds up the workflow instance that sends.
    /// </summary>
    [OneWay]
    Task OnEvents(List<WorkflowLifecycleEvent> events);
}

/// <summary>
/// The open lifecycle-event subscriptions of the cluster (key 0). In memory only: the gRPC service
/// renews every subscription each <see cref="LifecycleEventOptions.HeartbeatInterval"/>, so a
/// reactivated hub refills within one interval. Read by every silo's
/// <see cref="LifecycleEventFanout"/> each <see cref="LifecycleEventOptions.RefreshInterval"/>.
/// </summary>
public interface ILifecycleEventHubGrain : IGrainWithIntegerKey
{
    /// <summary>
    /// Adds or renews the subscription behind <paramref name="connectionId"/>. <c>true</c> when it
    /// was not there: a first join, or a renewal after the hub lost it (reactivated, or expired).
    /// </summary>
    Task<bool> Join(string connectionId, ILifecycleEventSubscriber subscriber, LifecycleEventFilter filter);

    /// <summary>Removes the subscription behind <paramref name="connectionId"/>; no-op when absent.</summary>
    Task Leave(string connectionId);

    /// <summary>
    /// The subscriptions renewed within <see cref="LifecycleEventOptions.SubscriberTimeout"/>;
    /// drops the expired ones (so not <c>[ReadOnly]</c>).
    /// </summary>
    Task<List<LifecycleSubscription>> GetSubscriptions();
}

/// <summary>A subscriber and what it receives.</summary>
[GenerateSerializer]
public sealed record LifecycleSubscription(
    [property: Id(0)] string ConnectionId,
    [property: Id(1)] ILifecycleEventSubscriber Subscriber,
    [property: Id(2)] LifecycleEventFilter Filter);
