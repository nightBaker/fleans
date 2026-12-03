using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Concurrency;

namespace Fleans.Application.LifecycleEvents;

/// <inheritdoc cref="ILifecycleEventHubGrain"/>
/// <remarks>Reentrant: every method is synchronous, so turns never interleave mid-update.</remarks>
[Reentrant]
public sealed partial class LifecycleEventHubGrain : Grain, ILifecycleEventHubGrain
{
    private readonly Dictionary<string, (LifecycleSubscription Subscription, DateTimeOffset RenewedAt)> _subscriptions = new(StringComparer.Ordinal);
    private readonly LifecycleEventOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LifecycleEventHubGrain> _logger;

    public LifecycleEventHubGrain(
        IOptions<LifecycleEventOptions> options,
        TimeProvider timeProvider,
        ILogger<LifecycleEventHubGrain> logger)
    {
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public Task<bool> Join(string connectionId, ILifecycleEventSubscriber subscriber, LifecycleEventFilter filter)
    {
        var joined = !_subscriptions.ContainsKey(connectionId);
        _subscriptions[connectionId] = (new LifecycleSubscription(connectionId, subscriber, filter), _timeProvider.GetUtcNow());
        if (joined)
            LogJoined(connectionId);
        else
            LogRenewed(connectionId);
        return Task.FromResult(joined);
    }

    public Task Leave(string connectionId)
    {
        if (_subscriptions.Remove(connectionId))
            LogLeft(connectionId);
        return Task.CompletedTask;
    }

    public Task<List<LifecycleSubscription>> GetSubscriptions()
    {
        var cutoff = _timeProvider.GetUtcNow() - _options.SubscriberTimeout;
        foreach (var expired in _subscriptions.Where(kv => kv.Value.RenewedAt < cutoff).Select(kv => kv.Key).ToList())
        {
            _subscriptions.Remove(expired);
            LogExpired(expired);
        }
        return Task.FromResult(_subscriptions.Values.Select(s => s.Subscription).ToList());
    }

    [LoggerMessage(EventId = 14700, Level = LogLevel.Information,
        Message = "Lifecycle-event subscription {ConnectionId} joined")]
    private partial void LogJoined(string connectionId);

    [LoggerMessage(EventId = 14703, Level = LogLevel.Debug,
        Message = "Lifecycle-event subscription {ConnectionId} renewed")]
    private partial void LogRenewed(string connectionId);

    [LoggerMessage(EventId = 14701, Level = LogLevel.Information,
        Message = "Lifecycle-event subscription {ConnectionId} left")]
    private partial void LogLeft(string connectionId);

    [LoggerMessage(EventId = 14702, Level = LogLevel.Warning,
        Message = "Lifecycle-event subscription {ConnectionId} dropped: not renewed within the subscriber timeout")]
    private partial void LogExpired(string connectionId);
}
