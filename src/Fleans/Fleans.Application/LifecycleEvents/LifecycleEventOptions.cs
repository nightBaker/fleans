namespace Fleans.Application.LifecycleEvents;

/// <summary>
/// Timing of the workflow lifecycle event subscriptions (<c>Fleans:LifecycleEvents</c>,
/// <c>workflow_lifecycle_events.proto</c>, #1166).
/// </summary>
public sealed class LifecycleEventOptions
{
    public const string SectionName = "Fleans:LifecycleEvents";

    /// <summary>
    /// How often each silo reloads the subscriber list from <see cref="ILifecycleEventHubGrain"/>.
    /// A new subscription is told it is in effect (<c>Subscribed</c>) twice this long after it
    /// joined, once every silo has seen it. Default 1 s.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How often an open subscription is renewed with the hub and its stream gets a heartbeat. Default 15 s.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// A subscription not renewed for this long is dropped — the bound on how long the silos keep
    /// sending to a subscriber behind a crashed API process. Must exceed
    /// <see cref="HeartbeatInterval"/>. Default 45 s.
    /// </summary>
    public TimeSpan SubscriberTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Events queued for one subscriber stream before further ones are dropped (the subscriber
    /// reads too slowly). Default 10 000.
    /// </summary>
    public int MaxQueuedEvents { get; set; } = 10_000;

    /// <summary>
    /// Open subscriber streams one API process accepts; a further <c>Subscribe</c> is refused
    /// with <c>RESOURCE_EXHAUSTED</c>. Each stream holds a queue of up to
    /// <see cref="MaxQueuedEvents"/> events. Default 100.
    /// </summary>
    public int MaxSubscribers { get; set; } = 100;
}
