using Fleans.Application.Effects;
using Fleans.Application.Placement;
using Fleans.Domain;
using Fleans.Domain.States;
using Microsoft.Extensions.Logging;
using Orleans.Concurrency;
using Orleans.Runtime;
using System.Dynamic;

namespace Fleans.Application.Grains;

// [Reentrant] is required so that Subscribe/Unsubscribe can reenter during
// DeliverMessage (the workflow grain's HandleMessageDelivery call chain may
// emit SubscribeMessageEffect targeting this same grain). A SemaphoreSlim
// mutex serialises all state-mutation windows; the mutex is released before
// awaiting external grains so reentrancy can proceed without deadlock. A
// 3-state machine (Empty → Subscribed → Delivering) with a pending-intent
// slot buffers Subscribe/Unsubscribe calls that arrive mid-delivery.
[Reentrant]
[CorePlacement]
public partial class MessageCorrelationGrain : Grain, IMessageCorrelationGrain
{
    private readonly IPersistentState<MessageCorrelationState> _state;
    private readonly IGrainFactory _grainFactory;
    private readonly ILogger<MessageCorrelationGrain> _logger;
    private readonly SemaphoreSlim _mutex = new(1, 1);

    public MessageCorrelationGrain(
        [PersistentState("state", GrainStorageNames.MessageCorrelations)]
        IPersistentState<MessageCorrelationState> state,
        IGrainFactory grainFactory,
        ILogger<MessageCorrelationGrain> logger)
    {
        _state = state;
        _grainFactory = grainFactory;
        _logger = logger;
    }

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var key = this.GetPrimaryKeyString();

        if (_state.State.Status == MessageSubscriptionStatus.Delivering)
        {
            _state.State.Status = MessageSubscriptionStatus.Subscribed;
            _state.State.Pending = null;
            await _state.WriteStateAsync();
            LogCrashRecovery(key);
        }
        else if (_state.State.Subscription is not null
                 && _state.State.Status == MessageSubscriptionStatus.Empty)
        {
            _state.State.Status = MessageSubscriptionStatus.Subscribed;
        }
    }

    public async ValueTask Subscribe(Guid workflowInstanceId, string activityId, Guid hostActivityInstanceId,
        string processDefinitionKey, string? businessId = null)
    {
        var grainKey = this.GetPrimaryKeyString();
        // The grain key stays the row key (MessageName); CorrelationKey holds the caller's raw key.
        var correlationKey = MessageCorrelationKey.Parse(grainKey).CorrelationKey;

        await _mutex.WaitAsync();
        try
        {
            switch (_state.State.Status)
            {
                case MessageSubscriptionStatus.Empty:
                    _state.State.Subscription = new MessageSubscription(
                        workflowInstanceId, activityId, hostActivityInstanceId, correlationKey)
                        { MessageName = grainKey, BusinessId = businessId, ProcessDefinitionKey = processDefinitionKey };
                    _state.State.Status = MessageSubscriptionStatus.Subscribed;
                    await _state.WriteStateAsync();
                    LogSubscribed(grainKey, workflowInstanceId, activityId);
                    break;

                // The same subscriber again (a non-interrupting multiple boundary re-arming every
                // message it waits for, #1138) is a no-op; another one is a duplicate.
                case MessageSubscriptionStatus.Subscribed
                    when _state.State.Subscription is { } current
                         && current.WorkflowInstanceId == workflowInstanceId
                         && current.ActivityId == activityId
                         && current.HostActivityInstanceId == hostActivityInstanceId:
                    break;

                case MessageSubscriptionStatus.Subscribed:
                    throw new InvalidOperationException(
                        $"Duplicate subscription: grain '{grainKey}' already has a subscriber.");

                case MessageSubscriptionStatus.Delivering:
                    var pendingSub = new MessageSubscription(
                        workflowInstanceId, activityId, hostActivityInstanceId, correlationKey)
                        { MessageName = grainKey, BusinessId = businessId, ProcessDefinitionKey = processDefinitionKey };
                    _state.State.Pending = new PendingMessageIntent(pendingSub);
                    await _state.WriteStateAsync();
                    LogSubscribeBuffered(grainKey);
                    break;
            }
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async ValueTask Unsubscribe(Guid workflowInstanceId, Guid hostActivityInstanceId)
    {
        var grainKey = this.GetPrimaryKeyString();
        bool IsCallers(MessageSubscription? subscription)
            => subscription is not null
               && subscription.WorkflowInstanceId == workflowInstanceId
               && subscription.HostActivityInstanceId == hostActivityInstanceId;

        await _mutex.WaitAsync();
        try
        {
            switch (_state.State.Status)
            {
                case MessageSubscriptionStatus.Empty:
                    break;

                case MessageSubscriptionStatus.Subscribed when IsCallers(_state.State.Subscription):
                    _state.State.Subscription = null;
                    _state.State.Status = MessageSubscriptionStatus.Empty;
                    await _state.ClearStateAsync();
                    LogUnsubscribed(grainKey);
                    break;

                // The caller's subscribe that was buffered during the delivery is dropped.
                case MessageSubscriptionStatus.Delivering when IsCallers(_state.State.Pending?.Subscription):
                    _state.State.Pending = null;
                    await _state.WriteStateAsync();
                    LogUnsubscribeBuffered(grainKey);
                    break;

                // The message is going to the caller's subscription: the delivery consumes it.
                case MessageSubscriptionStatus.Delivering when IsCallers(_state.State.Subscription):
                    break;

                // The key holds another subscriber's subscription: the caller's own was consumed
                // or never registered (a duplicate), so there is nothing of the caller's to remove.
                default:
                    LogUnsubscribeNotOwner(grainKey, workflowInstanceId, hostActivityInstanceId);
                    break;
            }
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async ValueTask<MessageReceiver?> DeliverMessage(ExpandoObject variables, ProcessScope scope, string? operationId = null,
        string? businessId = null)
    {
        var grainKey = this.GetPrimaryKeyString();
        operationId ??= $"message:{Guid.NewGuid()}";
        MessageSubscription subscription;
        bool attemptedBefore;

        // A receiver this send may not reach, by business id (#1238) or by process (#1269), is the
        // same outcome as no subscription: the caller cannot tell that a foreign instance waits.
        bool MayReceive(MessageSubscription candidate) =>
            (businessId is null || candidate.BusinessId == businessId)
            && scope.Contains(candidate.ProcessDefinitionKey);

        await _mutex.WaitAsync();
        try
        {
            switch (_state.State.Status)
            {
                case MessageSubscriptionStatus.Empty:
                    LogDeliveryNoMatch(grainKey);
                    return null;

                // Checked before the repeat below, which names the instance (#1250).
                case MessageSubscriptionStatus.Subscribed when !MayReceive(_state.State.Subscription!):
                    LogDeliveryForeignSubscriber(grainKey);
                    return null;

                // A repeat of the delivery that failed after its instance applied it and moved on to
                // the subscriber it buffered meanwhile (#1171): delivered, and not to that subscriber.
                // That subscriber is the same instance, so its id names the receiver (#1250):
                // AppliedOperationId is set only when the buffered subscriber has the failed delivery's
                // WorkflowInstanceId (see the catch block below), and while Subscribed another
                // instance's Subscribe throws instead of replacing it.
                case MessageSubscriptionStatus.Subscribed when _state.State.AppliedOperationId == operationId:
                    LogRepeatAcknowledged(grainKey, operationId);
                    return ReceiverOf(_state.State.Subscription!);

                case MessageSubscriptionStatus.Subscribed:
                    subscription = _state.State.Subscription!;
                    _state.State.Status = MessageSubscriptionStatus.Delivering;
                    break;

                // The same while the subscriber's own delivery is in flight: a foreign send is not
                // refused as concurrent (409), which would tell the caller that the key is taken. A send
                // for the subscriber buffered meanwhile is not foreign: it is refused, so the caller
                // retries it once that subscriber takes the key.
                case MessageSubscriptionStatus.Delivering
                    when !MayReceive(_state.State.Subscription!)
                         && !(_state.State.Pending is { } buffered && MayReceive(buffered.Subscription)):
                    LogDeliveryForeignSubscriber(grainKey);
                    return null;

                case MessageSubscriptionStatus.Delivering:
                    throw new InvalidOperationException(
                        $"Concurrent delivery: grain '{grainKey}' is already delivering.");

                default:
                    throw new InvalidOperationException($"Unexpected status: {_state.State.Status}");
            }

            // Persisted before the call, so a silo that dies mid-delivery leaves the mark too.
            attemptedBefore = _state.State.DeliveryAttempted;
            if (!attemptedBefore)
            {
                _state.State.DeliveryAttempted = true;
                try
                {
                    await _state.WriteStateAsync();
                }
                catch
                {
                    _state.State.DeliveryAttempted = false;
                    _state.State.Status = MessageSubscriptionStatus.Subscribed;
                    throw;
                }
            }
        }
        finally
        {
            _mutex.Release();
        }

        bool consumed;
        try
        {
            // A transient failure is retried with the same operation id: if the failed attempt
            // applied the message, the instance acknowledges the retry instead of applying it again,
            // so a non-interrupting boundary fires once (#1155). Three attempts keep the grain in
            // Delivering, where a concurrent send to the key is refused, for well under a second.
            consumed = await _grainFactory.CallWithRetry<IWorkflowInstanceGrain, bool>(
                subscription.WorkflowInstanceId, operationId,
                async instance =>
                {
                    try
                    {
                        return await instance.HandleMessageDelivery(
                            operationId, subscription.ActivityId, subscription.HostActivityInstanceId, variables);
                    }
                    catch
                    {
                        // The failed attempt may have applied the message, and the record of it may
                        // be pruned before the retry (a catch's host finished): the retry's "not
                        // consumed" then still counts as delivered, as for an earlier failed call.
                        attemptedBefore = true;
                        throw;
                    }
                },
                maxAttempts: 3);
        }
        catch (Exception)
        {
            await _mutex.WaitAsync();
            try
            {
                // A subscribe the same instance buffered meanwhile means it applied the message: it
                // persists a transition before subscribing, and it runs no other turn during this
                // call. So that subscriber (the next catch on this key, a re-armed listener) replaces
                // the one the message went to, as after a delivery that succeeds, and a repeat of
                // this operation is acknowledged instead of delivered to it (#1171). Any other failure
                // keeps the subscription the message went to.
                var applied = _state.State.Pending is { } pending
                              && pending.Subscription.WorkflowInstanceId == subscription.WorkflowInstanceId;
                if (applied)
                {
                    _state.State.Subscription = _state.State.Pending!.Subscription;
                    _state.State.DeliveryAttempted = false;
                    _state.State.AppliedOperationId = operationId;
                }
                _state.State.Status = MessageSubscriptionStatus.Subscribed;
                _state.State.Pending = null;
                await _state.WriteStateAsync();
                LogDeliveryFailedRestored(grainKey, applied);
            }
            finally
            {
                _mutex.Release();
            }
            throw;
        }

        bool pendingMaterialized;
        await _mutex.WaitAsync();
        try
        {
            if (_state.State.Pending is { } pending)
            {
                _state.State.Subscription = pending.Subscription;
                _state.State.Status = MessageSubscriptionStatus.Subscribed;
                _state.State.Pending = null;
                _state.State.DeliveryAttempted = false;
                _state.State.AppliedOperationId = null;
                await _state.WriteStateAsync();
                LogPendingMaterialized(grainKey);
                pendingMaterialized = true;
            }
            else
            {
                _state.State.Subscription = null;
                _state.State.Status = MessageSubscriptionStatus.Empty;
                _state.State.DeliveryAttempted = false;
                _state.State.AppliedOperationId = null;
                await _state.ClearStateAsync();
                pendingMaterialized = false;
            }
        }
        finally
        {
            _mutex.Release();
        }

        // Not consumed after an earlier attempt failed: that attempt may have applied the message
        // before failing, so it counts as delivered rather than being delivered again elsewhere.
        if (consumed || attemptedBefore)
        {
            LogDelivered(grainKey, subscription.WorkflowInstanceId, subscription.ActivityId, consumed);
            return ReceiverOf(subscription);
        }

        // A stale subscription (the instance no longer waits on it): reported undelivered so the
        // send goes on to message start events (#847).
        LogDeliveryNotConsumed(grainKey, subscription.WorkflowInstanceId, subscription.ActivityId, pendingMaterialized);
        return null;
    }

    private static MessageReceiver ReceiverOf(MessageSubscription subscription) =>
        new(subscription.WorkflowInstanceId, subscription.ProcessDefinitionKey);

    [LoggerMessage(EventId = 9003, Level = LogLevel.Warning,
        Message = "Message correlation '{GrainKey}' was stale: workflowInstanceId={WorkflowInstanceId}, activityId={ActivityId} no longer waits on it. The message is reported undelivered; the stale subscription is gone (replaced by a subscribe that arrived meanwhile: {PendingMaterialized})")]
    private partial void LogDeliveryNotConsumed(string grainKey, Guid workflowInstanceId, string activityId, bool pendingMaterialized);

    [LoggerMessage(EventId = 9000, Level = LogLevel.Information,
        Message = "Message correlation '{GrainKey}' subscription registered: workflowInstanceId={WorkflowInstanceId}, activityId={ActivityId}")]
    private partial void LogSubscribed(string grainKey, Guid workflowInstanceId, string activityId);

    [LoggerMessage(EventId = 9001, Level = LogLevel.Information,
        Message = "Message correlation '{GrainKey}' subscription removed")]
    private partial void LogUnsubscribed(string grainKey);

    [LoggerMessage(EventId = 9002, Level = LogLevel.Information,
        Message = "Message correlation '{GrainKey}' delivered: workflowInstanceId={WorkflowInstanceId}, activityId={ActivityId}, consumed by this attempt={Consumed} (false: an earlier attempt that failed applied it)")]
    private partial void LogDelivered(string grainKey, Guid workflowInstanceId, string activityId, bool consumed);

    [LoggerMessage(EventId = 9004, Level = LogLevel.Debug,
        Message = "Message correlation '{GrainKey}' delivery failed: no active subscription")]
    private partial void LogDeliveryNoMatch(string grainKey);

    [LoggerMessage(EventId = 9005, Level = LogLevel.Debug,
        Message = "Message correlation '{GrainKey}': subscribe buffered as pending (delivering)")]
    private partial void LogSubscribeBuffered(string grainKey);

    [LoggerMessage(EventId = 9006, Level = LogLevel.Debug,
        Message = "Message correlation '{GrainKey}': unsubscribe buffered (cleared pending, delivering)")]
    private partial void LogUnsubscribeBuffered(string grainKey);

    [LoggerMessage(EventId = 9007, Level = LogLevel.Debug,
        Message = "Message correlation '{GrainKey}': pending intent materialized after delivery")]
    private partial void LogPendingMaterialized(string grainKey);

    [LoggerMessage(EventId = 9008, Level = LogLevel.Warning,
        Message = "Message correlation '{GrainKey}': delivery failed, restored Subscribed (applied by the instance, so subscribed to what it buffered meanwhile: {Applied})")]
    private partial void LogDeliveryFailedRestored(string grainKey, bool applied);

    [LoggerMessage(EventId = 9030, Level = LogLevel.Information,
        Message = "Message correlation '{GrainKey}': repeat of operation {OperationId}, which the instance applied before its delivery failed; acknowledged without delivering it")]
    private partial void LogRepeatAcknowledged(string grainKey, string operationId);

    [LoggerMessage(EventId = 9031, Level = LogLevel.Debug,
        Message = "Message correlation '{GrainKey}' delivery failed: the subscriber has another business id or a process the sender may not reach")]
    private partial void LogDeliveryForeignSubscriber(string grainKey);

    [LoggerMessage(EventId = 9032, Level = LogLevel.Information,
        Message = "Message correlation '{GrainKey}': unsubscribe of workflowInstanceId={WorkflowInstanceId}, hostActivityInstanceId={HostActivityInstanceId} ignored — the key holds another subscriber's subscription")]
    private partial void LogUnsubscribeNotOwner(string grainKey, Guid workflowInstanceId, Guid hostActivityInstanceId);

    [LoggerMessage(EventId = 9009, Level = LogLevel.Warning,
        Message = "Message correlation '{GrainKey}': crash recovery — reverted Delivering to Subscribed")]
    private partial void LogCrashRecovery(string grainKey);
}
