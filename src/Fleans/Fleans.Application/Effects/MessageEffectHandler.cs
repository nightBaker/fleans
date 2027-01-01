using Fleans.Application.Grains;
using Fleans.Domain.Effects;
using Microsoft.Extensions.Logging;

namespace Fleans.Application.Effects;

public partial class MessageEffectHandler : IEffectHandler
{
    private readonly ILogger<MessageEffectHandler> _logger;

    public MessageEffectHandler(ILogger<MessageEffectHandler> logger)
    {
        _logger = logger;
    }

    public bool CanHandle(IInfrastructureEffect effect) =>
        effect is SubscribeMessageEffect or UnsubscribeMessageEffect;

    public async Task HandleAsync(IInfrastructureEffect effect, IEffectContext context)
    {
        switch (effect)
        {
            case SubscribeMessageEffect subMsg:
                await PerformMessageSubscribe(subMsg, context);
                break;

            case UnsubscribeMessageEffect unsubMsg:
                try
                {
                    // Key building is inside the try too: an invalid key is a cleanup failure.
                    var unsubMsgKey = MessageCorrelationKey.BuildForValue(unsubMsg.MessageName, unsubMsg.CorrelationKey);
                    var unsubMsgGrain = context.GrainFactory.GetGrain<IMessageCorrelationGrain>(unsubMsgKey);
                    await unsubMsgGrain.Unsubscribe(unsubMsg.WorkflowInstanceId, unsubMsg.HostActivityInstanceId);
                }
                catch (Exception ex)
                {
                    // Cleanup-path failure: the activity that owned this subscription has
                    // already completed or been cancelled by the time we reach this handler,
                    // so failing the workflow now would violate the "Each activity instance
                    // executes at most once" invariant (CLAUDE.md Design Constraints).
                    // Log only.
                    LogMessageUnsubscribeFailed(unsubMsg.MessageName, unsubMsg.CorrelationKey, ex);
                }
                break;

            default:
                throw new InvalidOperationException($"Unexpected effect type in {nameof(MessageEffectHandler)}: {effect.GetType().Name}");
        }
    }

    private async Task PerformMessageSubscribe(SubscribeMessageEffect subMsg, IEffectContext context)
    {
        try
        {
            // Key building is inside the try: an invalid key (e.g. empty correlation key) is a
            // registration-path failure and MUST route to FailActivity, not escape and stall
            // the workflow (#761).
            var grainKey = MessageCorrelationKey.BuildForValue(subMsg.MessageName, subMsg.CorrelationKey);
            var corrGrain = context.GrainFactory.GetGrain<IMessageCorrelationGrain>(grainKey);

            await context.PersistStateAsync(); // persist before external call
            await corrGrain.Subscribe(subMsg.WorkflowInstanceId, subMsg.ActivityId, subMsg.HostActivityInstanceId,
                subMsg.ProcessDefinitionKey, subMsg.BusinessId);
            LogMessageSubscriptionRegistered(subMsg.ActivityId, subMsg.MessageName, subMsg.CorrelationKey);
        }
        // The persist found the instance retiring (#845): not a registration failure — the turn
        // stops and the caller's retry reaches the next activation.
        catch (Exception ex) when (ex is not WorkflowInstanceStaleException)
        {
            LogMessageSubscriptionFailed(subMsg.ActivityId, subMsg.MessageName, subMsg.CorrelationKey, ex);
            await context.ProcessFailureEffects(subMsg.ActivityId, subMsg.HostActivityInstanceId, ex);
        }
    }

    [LoggerMessage(EventId = 1220, Level = LogLevel.Information,
        Message = "Message subscription registered for activity {ActivityId}: messageName={MessageName}, correlationKey={CorrelationKey}")]
    private partial void LogMessageSubscriptionRegistered(string activityId, string messageName, string correlationKey);

    [LoggerMessage(EventId = 1221, Level = LogLevel.Warning,
        Message = "Message subscription failed for activity {ActivityId}: messageName={MessageName}, correlationKey={CorrelationKey}")]
    private partial void LogMessageSubscriptionFailed(string activityId, string messageName, string correlationKey, Exception exception);

    [LoggerMessage(EventId = 1222, Level = LogLevel.Warning,
        Message = "Message unsubscribe failed for messageName={MessageName}, correlationKey={CorrelationKey} (cleanup-path; not failing workflow)")]
    private partial void LogMessageUnsubscribeFailed(string messageName, string correlationKey, Exception exception);
}
