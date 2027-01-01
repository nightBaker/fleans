using System.Threading.Channels;
using Fleans.Application.LifecycleEvents.Protocol;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProtoEvent = Fleans.Application.LifecycleEvents.Protocol.WorkflowLifecycleEvent;
using ProtoType = Fleans.Application.LifecycleEvents.Protocol.LifecycleEventType;

namespace Fleans.Application.LifecycleEvents.Grpc;

/// <summary>
/// The engine side of <c>workflow_lifecycle_events.proto</c> (#1166), hosted by Fleans.Api. A
/// <c>Subscribe</c> stream becomes an <see cref="ILifecycleEventSubscriber"/> observer joined to
/// <see cref="ILifecycleEventHubGrain"/>, renewed on every heartbeat and removed when the stream
/// closes. <c>Subscribed</c> is sent two refresh intervals after the join: by then every silo's
/// <see cref="LifecycleEventFanout"/> has reloaded a list that holds it. Events that reach the
/// connection before <c>Subscribed</c> are dropped, so the client's resync after <c>Subscribed</c>
/// covers everything before its first event. When a renewal finds the hub had lost the
/// subscription (reactivated, or expired after failed renewals), events were dropped meanwhile: the
/// stream is closed so the client reconnects and resyncs.
/// </summary>
public sealed partial class WorkflowLifecycleEventsGrpcService : WorkflowLifecycleEvents.WorkflowLifecycleEventsBase
{
    private const int MaxSubscriberNameLength = 256;

    // Open Subscribe streams of this process (a gRPC service instance lives for one call).
    private static int _openStreams;

    private readonly IGrainFactory _grainFactory;
    private readonly ILifecycleEventAccess _access;
    private readonly LifecycleEventOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WorkflowLifecycleEventsGrpcService> _logger;

    public WorkflowLifecycleEventsGrpcService(
        IGrainFactory grainFactory,
        ILifecycleEventAccess access,
        IOptions<LifecycleEventOptions> options,
        TimeProvider timeProvider,
        ILogger<WorkflowLifecycleEventsGrpcService> logger)
    {
        _grainFactory = grainFactory;
        _access = access;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public override async Task Subscribe(
        LifecycleSubscribeRequest request, IServerStreamWriter<LifecycleStreamMessage> responseStream, ServerCallContext context)
    {
        var filter = ToFilter(request, context);
        var subscriberName = request.SubscriberName;
        if (Interlocked.Increment(ref _openStreams) > _options.MaxSubscribers)
        {
            Interlocked.Decrement(ref _openStreams);
            throw new RpcException(new Status(StatusCode.ResourceExhausted,
                $"This API process already serves {_options.MaxSubscribers} lifecycle subscribers (Fleans:LifecycleEvents:MaxSubscribers)."));
        }
        try
        {
            await ServeAsync(subscriberName, filter, responseStream, context);
        }
        finally
        {
            Interlocked.Decrement(ref _openStreams);
        }
    }

    private async Task ServeAsync(
        string subscriberName, LifecycleEventFilter filter,
        IServerStreamWriter<LifecycleStreamMessage> responseStream, ServerCallContext context)
    {
        var connection = new LifecycleSubscriberConnection(_options.MaxQueuedEvents);
        // Orleans holds observers weakly: `connection` stays referenced until the stream closes.
        var subscriber = _grainFactory.CreateObjectReference<ILifecycleEventSubscriber>(connection);
        var hub = _grainFactory.GetGrain<ILifecycleEventHubGrain>(0);
        var ct = context.CancellationToken;
        using var background = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? heartbeats = null;
        try
        {
            try
            {
                await hub.Join(connection.ConnectionId, subscriber, filter);
            }
            catch (Exception ex)
            {
                LogSubscribeFailed(ex, subscriberName);
                throw new RpcException(new Status(StatusCode.Unavailable, "The engine could not register the subscription; retry."));
            }

            LogConnected(subscriberName, connection.ConnectionId);
            heartbeats = HeartbeatAsync(connection, subscriber, filter, background.Token);
            _ = AnnounceAsync(connection, background.Token);

            await foreach (var message in connection.Messages.ReadAllAsync(ct))
                await responseStream.WriteAsync(message, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The subscriber closed the stream, or this process is shutting down.
        }
        finally
        {
            await background.CancelAsync();
            if (heartbeats is not null)
                await heartbeats;
            connection.Close();
            try
            {
                await hub.Leave(connection.ConnectionId);
            }
            catch (Exception ex)
            {
                // The hub drops it after the subscriber timeout.
                LogLeaveFailed(ex, connection.ConnectionId);
            }
            _grainFactory.DeleteObjectReference<ILifecycleEventSubscriber>(subscriber);
            LogDisconnected(subscriberName, connection.ConnectionId, connection.Dropped);
        }
    }

    private async Task AnnounceAsync(LifecycleSubscriberConnection connection, CancellationToken ct)
    {
        try
        {
            await Task.Delay(_options.RefreshInterval * 2, _timeProvider, ct);
            if (!connection.Announce())
            {
                // The queue is full: without Subscribed the client would never resync.
                LogAnnounceDropped(connection.ConnectionId);
                connection.Close();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HeartbeatAsync(
        LifecycleSubscriberConnection connection, ILifecycleEventSubscriber subscriber, LifecycleEventFilter filter,
        CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.HeartbeatInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                connection.Heartbeat();
                try
                {
                    if (await _grainFactory.GetGrain<ILifecycleEventHubGrain>(0).Join(connection.ConnectionId, subscriber, filter))
                    {
                        // The hub had lost it: the silos dropped this subscriber's events until now.
                        LogSubscriptionLapsed(connection.ConnectionId);
                        connection.Close();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    LogRenewFailed(ex, connection.ConnectionId);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private LifecycleEventFilter ToFilter(LifecycleSubscribeRequest request, ServerCallContext context)
    {
        if (request.SubscriberName.Length > MaxSubscriberNameLength)
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                $"subscriber_name is longer than {MaxSubscriberNameLength} characters."));

        var types = new List<LifecycleEventType>();
        foreach (var type in request.EventTypes)
        {
            if (type == ProtoType.Unspecified || !System.Enum.IsDefined((LifecycleEventType)(int)type))
                throw new RpcException(new Status(StatusCode.InvalidArgument, $"Unknown event type {type}."));
            types.Add((LifecycleEventType)(int)type);
        }

        Guid? instanceId = null;
        if (request.HasWorkflowInstanceId)
        {
            if (!Guid.TryParse(request.WorkflowInstanceId, out var parsed))
                throw new RpcException(new Status(StatusCode.InvalidArgument, "workflow_instance_id is not a GUID."));
            instanceId = parsed;
        }

        // Read once: a change of the caller's grants takes effect when they reconnect.
        var workflowId = request.HasWorkflowId ? request.WorkflowId : null;
        return new LifecycleEventFilter(types, _access.ScopeFor(context, workflowId), workflowId, instanceId);
    }

    /// <summary>The proto form of <paramref name="evt"/>.</summary>
    internal static ProtoEvent ToProto(WorkflowLifecycleEvent evt)
    {
        var message = new ProtoEvent
        {
            EventId = evt.EventId,
            Type = (ProtoType)(int)evt.Type,
            WorkflowInstanceId = evt.WorkflowInstanceId.ToString("D"),
            WorkflowId = evt.WorkflowId,
            OccurredAt = Timestamp.FromDateTimeOffset(evt.OccurredAt),
            Sequence = evt.Sequence,
        };
        if (evt.ProcessDefinitionId is not null)
            message.ProcessDefinitionId = evt.ProcessDefinitionId;
        if (evt.BusinessId is not null)
            message.BusinessId = evt.BusinessId;

        var activityInstanceId = evt.ActivityInstanceId?.ToString("D") ?? "";
        var activityId = evt.ActivityId ?? "";
        switch (evt.Type)
        {
            case LifecycleEventType.UserTaskCreated:
                var created = new UserTaskCreated { ActivityInstanceId = activityInstanceId, ActivityId = activityId };
                if (evt.Assignee is not null)
                    created.Assignee = evt.Assignee;
                created.CandidateUsers.AddRange(evt.CandidateUsers ?? []);
                created.CandidateGroups.AddRange(evt.CandidateGroups ?? []);
                message.UserTaskCreated = created;
                break;
            case LifecycleEventType.UserTaskAssigned:
                message.UserTaskAssigned = new UserTaskAssigned
                    { ActivityInstanceId = activityInstanceId, ActivityId = activityId, UserId = evt.UserId ?? "" };
                break;
            case LifecycleEventType.UserTaskUnassigned:
                message.UserTaskUnassigned = new UserTaskUnassigned { ActivityInstanceId = activityInstanceId, ActivityId = activityId };
                break;
            case LifecycleEventType.UserTaskCompleted:
                message.UserTaskCompleted = new UserTaskCompleted { ActivityInstanceId = activityInstanceId, ActivityId = activityId };
                break;
            case LifecycleEventType.UserTaskCancelled:
                message.UserTaskCancelled = new UserTaskCancelled { ActivityInstanceId = activityInstanceId, ActivityId = activityId };
                break;
            case LifecycleEventType.UserTaskFailed:
                message.UserTaskFailed = new UserTaskFailed
                {
                    ActivityInstanceId = activityInstanceId, ActivityId = activityId,
                    ErrorCode = evt.ErrorCode ?? "", ErrorMessage = evt.ErrorMessage ?? "",
                };
                break;
            case LifecycleEventType.WorkflowCompleted:
                message.WorkflowCompleted = new WorkflowCompleted();
                break;
            case LifecycleEventType.WorkflowFailed:
                message.WorkflowFailed = new WorkflowFailed
                {
                    FailedActivityId = activityId, FailedActivityInstanceId = activityInstanceId,
                    ErrorCode = evt.ErrorCode ?? "", ErrorMessage = evt.ErrorMessage ?? "",
                };
                break;
            case LifecycleEventType.WorkflowCancelled:
                message.WorkflowCancelled = new WorkflowCancelled { Reason = evt.Reason ?? "" };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(evt), evt.Type, "Unknown lifecycle event type.");
        }
        return message;
    }

    [LoggerMessage(EventId = 14720, Level = LogLevel.Information,
        Message = "Lifecycle-event subscriber '{SubscriberName}' connected as {ConnectionId}")]
    private partial void LogConnected(string subscriberName, string connectionId);

    [LoggerMessage(EventId = 14721, Level = LogLevel.Information,
        Message = "Lifecycle-event subscriber '{SubscriberName}' ({ConnectionId}) disconnected; {Dropped} events were dropped because it read too slowly")]
    private partial void LogDisconnected(string subscriberName, string connectionId, long dropped);

    [LoggerMessage(EventId = 14722, Level = LogLevel.Warning,
        Message = "Registering lifecycle-event subscriber '{SubscriberName}' failed")]
    private partial void LogSubscribeFailed(Exception ex, string subscriberName);

    [LoggerMessage(EventId = 14723, Level = LogLevel.Warning,
        Message = "Renewing lifecycle-event subscription {ConnectionId} failed; retrying at the next heartbeat")]
    private partial void LogRenewFailed(Exception ex, string connectionId);

    [LoggerMessage(EventId = 14725, Level = LogLevel.Warning,
        Message = "Lifecycle-event subscription {ConnectionId} had lapsed in the hub (events were dropped); closing the stream so the subscriber resyncs")]
    private partial void LogSubscriptionLapsed(string connectionId);

    [LoggerMessage(EventId = 14726, Level = LogLevel.Warning,
        Message = "Lifecycle-event subscription {ConnectionId}: Subscribed could not be queued (the queue is full); closing the stream")]
    private partial void LogAnnounceDropped(string connectionId);

    [LoggerMessage(EventId = 14724, Level = LogLevel.Warning,
        Message = "Removing lifecycle-event subscription {ConnectionId} failed; it expires after the subscriber timeout")]
    private partial void LogLeaveFailed(Exception ex, string connectionId);
}

/// <summary>
/// One open <c>Subscribe</c> stream: the observer the silos call, and the bounded queue of
/// messages the service writes to the stream (a gRPC stream takes one writer at a time). Events
/// are dropped until <see cref="Announce"/> queued <c>Subscribed</c>; when the subscriber reads too
/// slowly and the queue is full, further events are dropped and counted.
/// </summary>
internal sealed class LifecycleSubscriberConnection(int capacity) : ILifecycleEventSubscriber
{
    private readonly Channel<LifecycleStreamMessage> _messages = Channel.CreateBounded<LifecycleStreamMessage>(
        new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private long _dropped;
    private volatile bool _announced;

    public string ConnectionId { get; } = Guid.NewGuid().ToString("N");

    public ChannelReader<LifecycleStreamMessage> Messages => _messages.Reader;

    /// <summary>Events not queued because the queue was full.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public Task OnEvents(List<WorkflowLifecycleEvent> events)
    {
        if (!_announced)
            return Task.CompletedTask;
        foreach (var evt in events)
        {
            if (!_messages.Writer.TryWrite(new LifecycleStreamMessage { Event = WorkflowLifecycleEventsGrpcService.ToProto(evt) }))
                Interlocked.Increment(ref _dropped);
        }
        return Task.CompletedTask;
    }

    /// <summary>Queues <c>Subscribed</c> and starts passing events; <c>false</c> when the queue is full.</summary>
    public bool Announce()
    {
        if (!_messages.Writer.TryWrite(new LifecycleStreamMessage { Subscribed = new Subscribed() }))
            return false;
        _announced = true;
        return true;
    }

    /// <summary>Queues a heartbeat; skipped when the queue is full (the stream is busy anyway).</summary>
    public void Heartbeat() => _messages.Writer.TryWrite(new LifecycleStreamMessage { Heartbeat = new LifecycleHeartbeat() });

    public void Close() => _messages.Writer.TryComplete();
}
