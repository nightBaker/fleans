using Fleans.Application.LifecycleEvents.Protocol;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ProtoEvent = Fleans.Application.LifecycleEvents.Protocol.WorkflowLifecycleEvent;

namespace Fleans.ExternalTasks.Sdk;

/// <summary>
/// Wires a lifecycle-event subscriber: <see cref="AddFleansLifecycleEventSubscriber{THandler}"/>
/// adds a hosted service that keeps one <c>Subscribe</c> stream open to the engine and hands each
/// event to <typeparamref name="THandler"/>.
/// </summary>
public static class WorkflowLifecycleSubscriberServiceCollectionExtensions
{
    /// <summary>
    /// Adds the hosted subscriber. Options bind from <c>Fleans:LifecycleEventSubscriber</c> (see
    /// <see cref="WorkflowLifecycleSubscriberOptions"/>); <paramref name="configure"/> runs after
    /// binding. Fails at startup without an <see cref="WorkflowLifecycleSubscriberOptions.EngineUrl"/>.
    /// One subscriber per process.
    /// </summary>
    public static IServiceCollection AddFleansLifecycleEventSubscriber<THandler>(
        this IServiceCollection services, Action<WorkflowLifecycleSubscriberOptions>? configure = null)
        where THandler : WorkflowLifecycleEventHandler
    {
        var options = services.AddOptions<WorkflowLifecycleSubscriberOptions>()
            .BindConfiguration(WorkflowLifecycleSubscriberOptions.SectionName);
        if (configure is not null)
            options.Configure(configure);
        options
            .Validate(o => o.EngineUrl is { IsAbsoluteUri: true },
                "Fleans:LifecycleEventSubscriber:EngineUrl must be an absolute URL of the Fleans API.")
            .Validate(o => o.ClientCredentials is null || o.ClientCredentials.IsComplete,
                "Fleans:LifecycleEventSubscriber:ClientCredentials needs TokenEndpoint (an absolute URL), ClientId and ClientSecret.")
            .Validate(o => o.ClientCredentials is null || string.IsNullOrEmpty(o.AccessToken),
                "Fleans:LifecycleEventSubscriber: set AccessToken or ClientCredentials, not both.")
            .PostConfigure(o => o.AccessTokenProvider ??= ClientCredentialsTokenSource.ProviderFor(o.ClientCredentials))
            .ValidateOnStart();

        services.TryAddScoped<WorkflowLifecycleEventHandler, THandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, WorkflowLifecycleSubscriberService>());
        return services;
    }
}

/// <summary>
/// The subscriber process's side of <c>workflow_lifecycle_events.proto</c>: keeps one
/// <c>Subscribe</c> stream open (re-subscribing after
/// <see cref="WorkflowLifecycleSubscriberOptions.ReconnectDelay"/> when it drops) and runs the
/// <see cref="WorkflowLifecycleEventHandler"/> for <c>Subscribed</c> and each event, one at a time.
/// </summary>
internal sealed partial class WorkflowLifecycleSubscriberService(
    IServiceScopeFactory scopeFactory,
    IOptions<WorkflowLifecycleSubscriberOptions> options,
    ILogger<WorkflowLifecycleSubscriberService> logger) : BackgroundService
{
    private readonly WorkflowLifecycleSubscriberOptions _options = options.Value;
    private readonly ILogger<WorkflowLifecycleSubscriberService> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var channel = EngineChannel.Create(
            _options.EngineUrl!, _options.UseGrpcWeb, _options.HttpHandler, _options.AccessToken, _options.AccessTokenProvider);
        var client = new WorkflowLifecycleEvents.WorkflowLifecycleEventsClient(channel);
        var request = BuildRequest();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var call = client.Subscribe(request, cancellationToken: stoppingToken);
                await foreach (var message in call.ResponseStream.ReadAllAsync(stoppingToken))
                {
                    switch (message.MessageCase)
                    {
                        case LifecycleStreamMessage.MessageOneofCase.Subscribed:
                            LogSubscribed(_options.EngineUrl!, _options.SubscriberName);
                            await RunHandlerAsync(h => h.OnSubscribedAsync(stoppingToken), "Subscribed", stoppingToken);
                            break;
                        case LifecycleStreamMessage.MessageOneofCase.Event:
                            var lifecycleEvent = FromProto(message.Event);
                            await RunHandlerAsync(h => h.HandleAsync(lifecycleEvent, stoppingToken), lifecycleEvent.EventId, stoppingToken);
                            break;
                    }
                }
                LogStreamEnded();
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                LogDisconnected(ex, _options.EngineUrl!, _options.ReconnectDelay);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (RpcException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await Task.Delay(_options.ReconnectDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task RunHandlerAsync(Func<WorkflowLifecycleEventHandler, Task> call, string what, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await call(scope.ServiceProvider.GetRequiredService<WorkflowLifecycleEventHandler>());
        }
        // A handler's own cancellation (an HttpClient timeout) is a handler failure, not a lost
        // stream: only the host stopping ends the subscription.
        catch (Exception ex) when (!(ex is OperationCanceledException && stoppingToken.IsCancellationRequested))
        {
            LogHandlerFailed(ex, what);
        }
    }

    private LifecycleSubscribeRequest BuildRequest()
    {
        var request = new LifecycleSubscribeRequest { SubscriberName = _options.SubscriberName };
        request.EventTypes.AddRange(_options.EventTypes.Select(t => (LifecycleEventType)(int)t));
        if (_options.WorkflowId is not null)
            request.WorkflowId = _options.WorkflowId;
        return request;
    }

    internal static WorkflowLifecycleEvent FromProto(ProtoEvent e)
    {
        var evt = new WorkflowLifecycleEvent(
            e.EventId,
            (WorkflowLifecycleEventType)(int)e.Type,
            Guid.Parse(e.WorkflowInstanceId),
            e.WorkflowId,
            e.HasProcessDefinitionId ? e.ProcessDefinitionId : null,
            e.HasBusinessId ? e.BusinessId : null,
            e.OccurredAt?.ToDateTimeOffset() ?? default,
            e.Sequence);

        return e.PayloadCase switch
        {
            ProtoEvent.PayloadOneofCase.UserTaskCreated => evt with
            {
                ActivityInstanceId = ParseId(e.UserTaskCreated.ActivityInstanceId),
                ActivityId = e.UserTaskCreated.ActivityId,
                Assignee = e.UserTaskCreated.HasAssignee ? e.UserTaskCreated.Assignee : null,
                CandidateUsers = e.UserTaskCreated.CandidateUsers.ToList(),
                CandidateGroups = e.UserTaskCreated.CandidateGroups.ToList(),
            },
            ProtoEvent.PayloadOneofCase.UserTaskAssigned => evt with
            {
                ActivityInstanceId = ParseId(e.UserTaskAssigned.ActivityInstanceId),
                ActivityId = e.UserTaskAssigned.ActivityId,
                UserId = e.UserTaskAssigned.UserId,
            },
            ProtoEvent.PayloadOneofCase.UserTaskUnassigned => evt with
            {
                ActivityInstanceId = ParseId(e.UserTaskUnassigned.ActivityInstanceId),
                ActivityId = e.UserTaskUnassigned.ActivityId,
            },
            ProtoEvent.PayloadOneofCase.UserTaskCompleted => evt with
            {
                ActivityInstanceId = ParseId(e.UserTaskCompleted.ActivityInstanceId),
                ActivityId = e.UserTaskCompleted.ActivityId,
            },
            ProtoEvent.PayloadOneofCase.UserTaskCancelled => evt with
            {
                ActivityInstanceId = ParseId(e.UserTaskCancelled.ActivityInstanceId),
                ActivityId = e.UserTaskCancelled.ActivityId,
            },
            ProtoEvent.PayloadOneofCase.UserTaskFailed => evt with
            {
                ActivityInstanceId = ParseId(e.UserTaskFailed.ActivityInstanceId),
                ActivityId = e.UserTaskFailed.ActivityId,
                ErrorCode = e.UserTaskFailed.ErrorCode,
                ErrorMessage = e.UserTaskFailed.ErrorMessage,
            },
            ProtoEvent.PayloadOneofCase.WorkflowFailed => evt with
            {
                ActivityInstanceId = ParseId(e.WorkflowFailed.FailedActivityInstanceId),
                ActivityId = e.WorkflowFailed.FailedActivityId,
                ErrorCode = e.WorkflowFailed.ErrorCode,
                ErrorMessage = e.WorkflowFailed.ErrorMessage,
            },
            ProtoEvent.PayloadOneofCase.WorkflowCancelled => evt with { Reason = e.WorkflowCancelled.Reason },
            _ => evt,
        };
    }

    private static Guid? ParseId(string value) => Guid.TryParse(value, out var id) ? id : null;

    [LoggerMessage(EventId = 14740, Level = LogLevel.Information,
        Message = "Subscribed to the lifecycle events of the Fleans engine at {EngineUrl} as '{SubscriberName}'")]
    private partial void LogSubscribed(Uri engineUrl, string subscriberName);

    [LoggerMessage(EventId = 14741, Level = LogLevel.Warning,
        Message = "Lost the lifecycle-event stream of the Fleans engine at {EngineUrl}; re-subscribing in {Delay}")]
    private partial void LogDisconnected(Exception ex, Uri engineUrl, TimeSpan delay);

    [LoggerMessage(EventId = 14742, Level = LogLevel.Information,
        Message = "The engine closed the lifecycle-event stream; re-subscribing")]
    private partial void LogStreamEnded();

    [LoggerMessage(EventId = 14743, Level = LogLevel.Error,
        Message = "The lifecycle-event handler failed on {What}; continuing with the next event")]
    private partial void LogHandlerFailed(Exception ex, string what);
}
