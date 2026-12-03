using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Fleans.Application.LifecycleEvents;

/// <summary>
/// A silo's sender of public lifecycle events (#1166): <c>WorkflowInstance</c> hands it each
/// journaled batch after <c>ConfirmEvents()</c>, and it calls the matching subscribers directly
/// (one-way observer calls). The subscriber list is a local copy of
/// <see cref="ILifecycleEventHubGrain"/>, reloaded every <see cref="LifecycleEventOptions.RefreshInterval"/>
/// while the silo is active, so the send path never makes a grain call or waits.
/// </summary>
/// <remarks>
/// At-most-once by design: a failed refresh keeps the last list, an event sent to a subscriber
/// that just left is lost, and a silo that crashes after the append and before the send loses
/// the batch. With no subscriber, <see cref="HasSubscribers"/> lets the instance skip the mapping.
/// </remarks>
public sealed partial class LifecycleEventFanout : ILifecycleParticipant<ISiloLifecycle>
{
    private readonly IGrainFactory _grainFactory;
    private readonly LifecycleEventOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LifecycleEventFanout> _logger;

    private volatile List<LifecycleSubscription> _subscriptions = [];
    private CancellationTokenSource? _cancellation;
    private Task? _loop;

    public LifecycleEventFanout(
        IGrainFactory grainFactory,
        IOptions<LifecycleEventOptions> options,
        TimeProvider timeProvider,
        ILogger<LifecycleEventFanout> logger)
    {
        _grainFactory = grainFactory;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>Whether any subscription was open at the last refresh.</summary>
    public bool HasSubscribers => _subscriptions.Count > 0;

    /// <summary>Sends <paramref name="events"/> (one instance's batch) to every subscriber whose filter matches.</summary>
    public void Publish(IReadOnlyList<WorkflowLifecycleEvent> events)
    {
        if (events.Count == 0)
            return;

        foreach (var subscription in _subscriptions)
        {
            var matching = events.Where(subscription.Filter.Matches).ToList();
            if (matching.Count == 0)
                continue;
            try
            {
                // One-way: returns once the message is queued; nothing to await.
                _ = subscription.Subscriber.OnEvents(matching);
            }
            catch (Exception ex)
            {
                LogSendFailed(ex, subscription.ConnectionId);
            }
        }
    }

    /// <summary>Reloads the subscriber list now; the loop calls it every refresh interval.</summary>
    internal async Task RefreshAsync()
    {
        try
        {
            var subscriptions = await _grainFactory.GetGrain<ILifecycleEventHubGrain>(0).GetSubscriptions();
            if (subscriptions.Count != _subscriptions.Count)
                LogSubscriptionsChanged(subscriptions.Count);
            _subscriptions = subscriptions;
        }
        catch (Exception ex)
        {
            LogRefreshFailed(ex);
        }
    }

    public void Participate(ISiloLifecycle lifecycle) =>
        lifecycle.Subscribe(nameof(LifecycleEventFanout), ServiceLifecycleStage.Active, _ => Start(), _ => StopAsync());

    private Task Start()
    {
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;
        _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await RefreshAsync();
            await Task.Delay(_options.RefreshInterval, _timeProvider, token);
        }
    }

    private async Task StopAsync()
    {
        if (_cancellation is null)
            return;
        await _cancellation.CancelAsync();
        try
        {
            await _loop!;
        }
        catch (OperationCanceledException)
        {
        }
        _cancellation.Dispose();
        _cancellation = null;
    }

    [LoggerMessage(EventId = 14710, Level = LogLevel.Warning,
        Message = "Reloading the lifecycle-event subscriptions failed; the silo keeps sending to the last known list")]
    private partial void LogRefreshFailed(Exception ex);

    [LoggerMessage(EventId = 14712, Level = LogLevel.Debug,
        Message = "The silo now sends lifecycle events to {Count} subscriptions")]
    private partial void LogSubscriptionsChanged(int count);

    [LoggerMessage(EventId = 14711, Level = LogLevel.Warning,
        Message = "Sending lifecycle events to subscription {ConnectionId} failed; the events are dropped for it")]
    private partial void LogSendFailed(Exception ex, string connectionId);
}
