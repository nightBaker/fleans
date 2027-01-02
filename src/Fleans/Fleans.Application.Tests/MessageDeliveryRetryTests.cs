using System.Dynamic;
using Fleans.Application.Grains;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;

namespace Fleans.Application.Tests;

/// <summary>
/// A message delivery whose call fails after the instance applied it is retried with the same
/// operation id; a non-interrupting listener must still fire once per message, stay armed for
/// the next one, and a later distinct message must not be taken for the retry (#1155).
/// </summary>
[TestClass]
public class MessageDeliveryRetryTests : WorkflowTestBase
{
    private const string MessageName = "statusUpdate";

    [TestMethod]
    public async Task NonInterruptingBoundary_DeliveryFailsAfterApply_RetryWithSameId_FiresOnce_NextMessageFires()
    {
        // Arrange
        var (instance, orderId) = await StartWithNonInterruptingBoundary();
        var instanceId = instance.GetPrimaryKey();
        var correlation = Correlation(orderId);
        MessageDeliveryFaults.FailNextDeliveriesAfterApply(instanceId, 1, () => new TimeoutException("Injected lost reply"));

        // Act — the first attempt applies, then fails; the sender repeats it with the same id
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => correlation.DeliverMessage(Payload("shipped"), "send-1").AsTask());
        var retried = await correlation.DeliverMessage(Payload("shipped"), "send-1") is not null;

        // Assert — one boundary path for the message
        Assert.IsTrue(retried, "the repeat is acknowledged as delivered");
        var afterRetry = await WaitForCondition(instanceId, s => s.ActiveActivities.Any(a => a.ActivityId == "record"));
        Assert.AreEqual(1, afterRetry.ActiveActivities.Count(a => a.ActivityId == "record"), "one boundary path per message");
        Assert.IsTrue(afterRetry.ActiveActivityIds.Contains("task1"), "the host stays active");

        // Act — a distinct message afterwards is applied, not taken for the repeat
        Assert.IsTrue(await DeliverMessageWhenSubscribed(MessageName, orderId, Payload("delivered")), "the subscription is still armed");

        // Assert
        var afterNext = await WaitForCondition(instanceId, s => s.ActiveActivities.Count(a => a.ActivityId == "record") == 2);
        Assert.AreEqual(2, afterNext.ActiveActivities.Count(a => a.ActivityId == "record"));
        Assert.IsFalse(afterNext.IsCompleted);
    }

    [TestMethod]
    public async Task NonInterruptingBoundary_TransientFailureAfterApply_RetriedInsideTheDelivery_FiresOnce()
    {
        // Arrange
        var (instance, orderId) = await StartWithNonInterruptingBoundary();
        var instanceId = instance.GetPrimaryKey();
        var callsBefore = MessageDeliveryFaults.CallsTo(instanceId);
        MessageDeliveryFaults.FailNextDeliveriesAfterApply(instanceId, 1, () => new OrleansException("Injected transient failure"));

        // Act — no operation id from the sender: the correlation grain retries its own call
        var delivered = await Correlation(orderId).DeliverMessage(Payload("shipped")) is not null;

        // Assert — retried once, applied once
        Assert.IsTrue(delivered);
        Assert.AreEqual(2, MessageDeliveryFaults.CallsTo(instanceId) - callsBefore, "the failed call was retried");
        var snapshot = await WaitForCondition(instanceId, s => s.ActiveActivities.Any(a => a.ActivityId == "record"));
        Assert.AreEqual(1, snapshot.ActiveActivities.Count(a => a.ActivityId == "record"), "one boundary path per message");

        // A second message still fires: the listener was re-armed
        Assert.IsTrue(await DeliverMessageWhenSubscribed(MessageName, orderId, Payload("delivered")));
        var afterNext = await WaitForCondition(instanceId, s => s.ActiveActivities.Count(a => a.ActivityId == "record") == 2);
        Assert.AreEqual(2, afterNext.ActiveActivities.Count(a => a.ActivityId == "record"));
    }

    [TestMethod]
    public async Task NonInterruptingBoundary_IdempotentSendFailsAfterApply_RepeatedSend_FiresOnce()
    {
        // Arrange — a send with an idempotency key, as POST /Execution/message makes it
        var (instance, orderId) = await StartWithNonInterruptingBoundary();
        var instanceId = instance.GetPrimaryKey();
        var send = Cluster.GrainFactory.GetGrain<IMessageDeduplicationGrain>(
            MessageDeduplicationKey.Build(MessageName, $"idem-{Guid.NewGuid():N}"));
        MessageDeliveryFaults.FailNextDeliveriesAfterApply(instanceId, 1, () => new TimeoutException("Injected lost reply"));

        // Act — the client repeats the send that failed
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => send.Send([MessageCorrelationValue.Single(orderId)], Payload("shipped"), null, ProcessScope.All));
        var repeated = await send.Send([MessageCorrelationValue.Single(orderId)], Payload("shipped"), null, ProcessScope.All);

        // Assert
        Assert.IsTrue(repeated.Delivered);
        var snapshot = await WaitForCondition(instanceId, s => s.ActiveActivities.Any(a => a.ActivityId == "record"));
        Assert.AreEqual(1, snapshot.ActiveActivities.Count(a => a.ActivityId == "record"), "one boundary path per send");
    }

    [TestMethod]
    public async Task NonInterruptingMessageEventSubProcess_DeliveryFailsAfterApply_RetryWithSameId_RunsHandlerOnce()
    {
        // Arrange — start → task1 → end, plus a non-interrupting message event sub-process
        var orderId = $"order-{Guid.NewGuid():N}";
        var msgStart = new MessageStartEvent("esp_msgStart", "msg1");
        var handler = new TaskActivity("handler");
        var espEnd = new EndEvent("esp_end");
        var esp = new EventSubProcess("esp")
        {
            Activities = [msgStart, handler, espEnd],
            SequenceFlows = [new SequenceFlow("esp_f1", msgStart, handler), new SequenceFlow("esp_f2", handler, espEnd)],
            IsInterrupting = false
        };
        var start = new StartEvent("start");
        var task = new TaskActivity("task1");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "ni-esp-message-retry",
            Activities = [start, task, end, esp],
            SequenceFlows = [new SequenceFlow("f1", start, task), new SequenceFlow("f2", task, end)],
            Messages = [new MessageDefinition("msg1", MessageName, "orderId")]
        };
        var instance = await Start(workflow, orderId);
        var instanceId = instance.GetPrimaryKey();
        await DeliverWhenSubscribedThenFail(instanceId, orderId);

        // Act
        var retried = await Correlation(orderId).DeliverMessage(Payload("shipped"), "send-1") is not null;

        // Assert — one handler for the message; the listener still fires for the next one
        Assert.IsTrue(retried);
        var afterRetry = await WaitForCondition(instanceId, s => s.ActiveActivities.Any(a => a.ActivityId == "handler"));
        Assert.AreEqual(1, afterRetry.ActiveActivities.Count(a => a.ActivityId == "handler"));
        Assert.IsTrue(await DeliverMessageWhenSubscribed(MessageName, orderId, Payload("delivered")));
        var afterNext = await WaitForCondition(instanceId, s => s.ActiveActivities.Count(a => a.ActivityId == "handler") == 2);
        Assert.AreEqual(2, afterNext.ActiveActivities.Count(a => a.ActivityId == "handler"));
    }

    [TestMethod]
    public async Task NextCatchOnTheSameKey_DeliveryFailsAfterApply_IsStillSubscribed_AndGetsTheNextMessage()
    {
        // Arrange — start → first (catch) → second (catch, same message and key) → end (#1171)
        var orderId = $"order-{Guid.NewGuid():N}";
        var start = new StartEvent("start");
        var first = new MessageIntermediateCatchEvent("first", "msg1");
        var second = new MessageIntermediateCatchEvent("second", "msg1");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "two-catches-one-key",
            Activities = [start, first, second, end],
            SequenceFlows =
            [
                new SequenceFlow("f1", start, first),
                new SequenceFlow("f2", first, second),
                new SequenceFlow("f3", second, end)
            ],
            Messages = [new MessageDefinition("msg1", MessageName, "orderId")]
        };
        var instance = await Start(workflow, orderId);
        var instanceId = instance.GetPrimaryKey();

        // Act — the first message completes "first" and subscribes "second", then the call fails;
        // the sender repeats it, then sends the next message
        await DeliverWhenSubscribedThenFail(instanceId, orderId);
        var afterFailure = await WaitForCondition(instanceId, s => s.ActiveActivityIds.Contains("second"));
        var foreignRepeat = await Correlation(orderId).DeliverMessage(Payload("shipped"), "send-1", businessId: "other-order");
        var repeated = await Correlation(orderId).DeliverMessage(Payload("shipped"), "send-1");
        var afterRepeat = await QueryService.GetStateSnapshot(instanceId);
        var next = await Correlation(orderId).DeliverMessage(Payload("delivered")) is not null;

        // Assert — the repeat is acknowledged without reaching "second"; the next message reaches it
        Assert.IsTrue(afterFailure.CompletedActivityIds.Contains("first"));
        Assert.IsNull(foreignRepeat, "a repeat scoped to another business id does not learn the instance (#1238)");
        Assert.AreEqual(instanceId, repeated?.WorkflowInstanceId, "the repeat counts as delivered, to this instance (#1250)");
        Assert.IsTrue(afterRepeat!.ActiveActivityIds.Contains("second"), "the repeat is not applied to the next catch");
        Assert.IsTrue(next);
        var done = await WaitForCondition(instanceId, s => s.IsCompleted);
        Assert.IsTrue(done.CompletedActivityIds.Contains("second"), "the second catch got the next message");
        CollectionAssert.Contains(done.CompletedActivityIds, "end");
    }

    [TestMethod]
    public async Task SubscribeOfAnotherInstance_DuringADeliveryThatFailsBeforeApply_DoesNotReplaceTheWaitingCatch()
    {
        // Arrange — start → wait (catch) → end
        var orderId = $"order-{Guid.NewGuid():N}";
        var start = new StartEvent("start");
        var wait = new MessageIntermediateCatchEvent("wait", "msg1");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "one-catch",
            Activities = [start, wait, end],
            SequenceFlows = [new SequenceFlow("f1", start, wait), new SequenceFlow("f2", wait, end)],
            Messages = [new MessageDefinition("msg1", MessageName, "orderId")]
        };
        var instance = await Start(workflow, orderId);
        var instanceId = instance.GetPrimaryKey();
        await WaitForCondition(instanceId, s => s.ActiveActivityIds.Contains("wait"));
        var correlation = Correlation(orderId);
        MessageDeliveryFaults.FailNextDeliveryBeforeApply(instanceId,
            during: () => correlation.Subscribe(Guid.NewGuid(), "otherCatch", Guid.NewGuid(), "process").AsTask(),
            error: () => new TimeoutException("Injected failure before apply"));

        // Act — the failed delivery, then the next message
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => correlation.DeliverMessage(Payload("shipped"), "send-1").AsTask());
        var next = await correlation.DeliverMessage(Payload("shipped"), "send-1") is not null;

        // Assert — the catch that waited still gets the message (#1171)
        Assert.IsTrue(next);
        var done = await WaitForCondition(instanceId, s => s.IsCompleted);
        CollectionAssert.Contains(done.CompletedActivityIds, "wait");
    }

    private async Task<(IWorkflowInstanceGrain Instance, string OrderId)> StartWithNonInterruptingBoundary()
    {
        // start → task1 (+ non-interrupting message boundary → record → recordEnd) → end
        var orderId = $"order-{Guid.NewGuid():N}";
        var start = new StartEvent("start");
        var task = new TaskActivity("task1");
        var boundary = new MessageBoundaryEvent("onStatus", "task1", "msg1", IsInterrupting: false);
        var record = new TaskActivity("record");
        var recordEnd = new EndEvent("recordEnd");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "ni-message-boundary-retry",
            Activities = [start, task, boundary, record, recordEnd, end],
            SequenceFlows =
            [
                new SequenceFlow("f1", start, task),
                new SequenceFlow("f2", task, end),
                new SequenceFlow("f3", boundary, record),
                new SequenceFlow("f4", record, recordEnd)
            ],
            Messages = [new MessageDefinition("msg1", MessageName, "orderId")]
        };
        var instance = await Start(workflow, orderId);
        await WaitForCondition(instance.GetPrimaryKey(), s => s.ActiveActivityIds.Contains("task1"));
        return (instance, orderId);
    }

    private async Task<IWorkflowInstanceGrain> Start(WorkflowDefinition workflow, string orderId)
    {
        var instance = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        dynamic vars = new ExpandoObject();
        vars.orderId = orderId;
        await instance.StartWorkflow(workflow, variables: (ExpandoObject)vars);
        return instance;
    }

    // The first delivery once the listener has subscribed, failing after the instance applied it.
    private async Task DeliverWhenSubscribedThenFail(Guid instanceId, string orderId)
    {
        MessageDeliveryFaults.FailNextDeliveriesAfterApply(instanceId, 1, () => new TimeoutException("Injected lost reply"));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                if (await Correlation(orderId).DeliverMessage(Payload("shipped"), "send-1") is null)
                {
                    Assert.IsTrue(DateTime.UtcNow < deadline, "the listener never subscribed");
                    await Task.Delay(50);
                    continue;
                }
                Assert.Fail("the injected failure was not raised");
            }
            catch (TimeoutException)
            {
                return;
            }
        }
    }

    private IMessageCorrelationGrain Correlation(string orderId) =>
        Cluster.GrainFactory.GetGrain<IMessageCorrelationGrain>(MessageCorrelationKey.Build(MessageName, orderId));

    private static ExpandoObject Payload(string status)
    {
        dynamic payload = new ExpandoObject();
        payload.status = status;
        return payload;
    }
}
