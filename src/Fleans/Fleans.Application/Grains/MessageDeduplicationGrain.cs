using System.Dynamic;
using Fleans.Application.Placement;
using Fleans.Application.StartEvents;
using Fleans.Domain;
using Fleans.Domain.States;
using Microsoft.Extensions.Logging;

namespace Fleans.Application.Grains;

/// <summary>
/// Makes a message send with an idempotency key happen once (#743). Not reentrant, so concurrent
/// sends of one key queue: the first does the work, the rest return its recorded outcome. The start
/// ids are persisted before the first start (<see cref="MessageDeduplicationState"/>), so a send
/// interrupted mid-way resumes on retry with the same instances instead of starting new ones.
/// </summary>
[CorePlacement]
public partial class MessageDeduplicationGrain : Grain, IMessageDeduplicationGrain
{
    private readonly IPersistentState<MessageDeduplicationState> _state;
    private readonly IGrainFactory _grainFactory;
    private readonly StartEventLauncher _startEvents;
    private readonly TimeProvider _time;
    private readonly ILogger<MessageDeduplicationGrain> _logger;

    public MessageDeduplicationGrain(
        [PersistentState("state", GrainStorageNames.MessageDeduplications)]
        IPersistentState<MessageDeduplicationState> state,
        IGrainFactory grainFactory,
        StartEventLauncher startEvents,
        TimeProvider time,
        ILogger<MessageDeduplicationGrain> logger)
    {
        _state = state;
        _grainFactory = grainFactory;
        _startEvents = startEvents;
        _time = time;
        _logger = logger;
    }

    private MessageDeduplicationState Record => _state.State;

    public async Task<SendMessageResult> Send(
        List<string> correlationValues, ExpandoObject variables, string? businessId, ProcessScope scope)
    {
        var key = this.GetPrimaryKeyString();
        var messageName = MessageDeduplicationKey.MessageNameOf(key);
        var now = _time.GetUtcNow();

        if (Record.IsRecorded(now))
        {
            // Not "not delivered", which would invite a retry that can never succeed (#1269).
            if (!Record.RecordedProcessDefinitionKeys.All(scope.Contains))
            {
                LogKeyInUseOutsideScope(key);
                throw new InvalidOperationException("The idempotency key is already in use.");
            }

            switch (Record.Status)
            {
                case MessageDeduplicationStatus.Correlated:
                    LogDuplicateAnswered(key, Record.Status, Record.ReceivedAt);
                    return SendMessageResult.CorrelatedTo(Record.CorrelatedInstanceId!.Value);
                case MessageDeduplicationStatus.Started:
                    LogDuplicateAnswered(key, Record.Status, Record.ReceivedAt);
                    return new SendMessageResult(Delivered: true, WorkflowInstanceIds: Record.StartedInstanceIds.ToList());
                case MessageDeduplicationStatus.Starting:
                    // An earlier send stopped between its plan and its last write (crash, timeout):
                    // run the same plan again — instances it already started ignore the repeat.
                    LogResumingStarts(key, Record.PlannedStarts.Count);
                    return await StartPlanned(key, messageName, variables, businessId);
            }
        }

        // The idempotency key and its window name the delivery: a repeat of a send whose delivery
        // failed after the instance applied it is acknowledged there instead of applied again, while
        // the same key after the window is a new message (#1155).
        var sentAt = Record.DeliveryWindowStart(now);
        MessageReceiver? receiver;
        try
        {
            receiver = await MessageDelivery.TryCorrelate(
                _grainFactory, messageName, correlationValues, businessId, variables, scope,
                operationId: $"message-send:{key}:{sentAt.UtcTicks}");
        }
        catch
        {
            await RememberFailedDelivery(key, sentAt);
            throw;
        }

        if (receiver is not null)
        {
            Record.RecordCorrelated(sentAt, receiver.WorkflowInstanceId, receiver.ProcessDefinitionKey);
            await _state.WriteStateAsync();
            LogCorrelatedRecorded(key, receiver.WorkflowInstanceId);
            return SendMessageResult.CorrelatedTo(receiver.WorkflowInstanceId);
        }

        var plan = await _startEvents.PlanMessageStarts(messageName, scope);
        if (plan.Count == 0)
            return new SendMessageResult(Delivered: false); // nothing happened, nothing to record

        Record.PlanStarts(plan, now);
        await _state.WriteStateAsync();
        LogStartsPlanned(key, plan.Count);

        return await StartPlanned(key, messageName, variables, businessId);
    }

    // Keeps the window start of a delivery that failed, so a repeat of the send reuses its operation
    // id. Best effort: if the write fails too, the repeat gets a new id, as before #1155.
    private async Task RememberFailedDelivery(string key, DateTimeOffset sentAt)
    {
        if (Record.ReceivedAt == sentAt && Record.Status == MessageDeduplicationStatus.None)
            return;

        Record.RecordFailedDelivery(sentAt);
        try
        {
            await _state.WriteStateAsync();
        }
        catch (Exception ex)
        {
            LogFailedDeliveryNotRemembered(key, ex);
        }
    }

    private async Task<SendMessageResult> StartPlanned(
        string key, string messageName, ExpandoObject variables, string? businessId)
    {
        var started = await _startEvents.StartPlanned(messageName, Record.PlannedStarts, variables, businessId);

        Record.CompleteStarts(started);
        await _state.WriteStateAsync();

        if (started.Count == 0)
        {
            LogNothingStarted(key);
            return new SendMessageResult(Delivered: false);
        }

        LogStartsRecorded(key, started.Count);
        return new SendMessageResult(Delivered: true, WorkflowInstanceIds: started);
    }

    [LoggerMessage(EventId = 14400, Level = LogLevel.Information,
        Message = "Message {DeduplicationKey} was already sent at {ReceivedAt} ({Status}); returned that outcome instead of sending it again")]
    private partial void LogDuplicateAnswered(string deduplicationKey, MessageDeduplicationStatus status, DateTimeOffset receivedAt);

    [LoggerMessage(EventId = 14401, Level = LogLevel.Debug,
        Message = "Message {DeduplicationKey} delivered to running instance {WorkflowInstanceId}; recorded")]
    private partial void LogCorrelatedRecorded(string deduplicationKey, Guid workflowInstanceId);

    [LoggerMessage(EventId = 14402, Level = LogLevel.Debug,
        Message = "Message {DeduplicationKey} will start {ProcessCount} process(es); instance ids recorded")]
    private partial void LogStartsPlanned(string deduplicationKey, int processCount);

    [LoggerMessage(EventId = 14403, Level = LogLevel.Debug,
        Message = "Message {DeduplicationKey} started {InstanceCount} instance(s); recorded")]
    private partial void LogStartsRecorded(string deduplicationKey, int instanceCount);

    [LoggerMessage(EventId = 14404, Level = LogLevel.Warning,
        Message = "Message {DeduplicationKey} was interrupted while starting {ProcessCount} process(es); resuming with the recorded instance ids")]
    private partial void LogResumingStarts(string deduplicationKey, int processCount);

    [LoggerMessage(EventId = 14406, Level = LogLevel.Warning,
        Message = "Message {DeduplicationKey}: delivery failed and its attempt could not be recorded; a repeat is delivered as a new message")]
    private partial void LogFailedDeliveryNotRemembered(string deduplicationKey, Exception exception);

    [LoggerMessage(EventId = 14407, Level = LogLevel.Information,
        Message = "Message {DeduplicationKey} refused: its idempotency key recorded a send to a process the sender may not reach")]
    private partial void LogKeyInUseOutsideScope(string deduplicationKey);

    [LoggerMessage(EventId = 14405, Level = LogLevel.Debug,
        Message = "Message {DeduplicationKey} started no instance; record dropped, so a retry sends it again")]
    private partial void LogNothingStarted(string deduplicationKey);
}
