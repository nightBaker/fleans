using Fleans.Application.Grains;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;
using System.Dynamic;

namespace Fleans.Application.Tests;

/// <summary>
/// #1250 — a send that is delivered to a waiting instance names that instance: the one that holds
/// the subscription (a called child, not its root), marked <c>Correlated</c> so it is told apart
/// from the instances a message start event creates. A repeat with the same idempotency key
/// answers with the same id.
/// </summary>
[TestClass]
public class MessageSendReceiverTests : WorkflowTestBase
{
    private IWorkflowCommandService CommandService => GetSiloService<IWorkflowCommandService>();

    [TestMethod]
    public async Task CatchOnTheRootInstance_ReturnsTheRootId()
    {
        // Arrange — start → catch → end
        var key = Key();
        var instanceId = await Start(CatchProcess("receiver-root", "receiverRootMsg"), key);

        // Act
        var result = await SendWhenSubscribed("receiverRootMsg", key);

        // Assert
        AssertCorrelatedTo(instanceId, result);
        Assert.IsTrue((await WaitForCondition(instanceId, s => s.IsCompleted)).IsCompleted);
    }

    [TestMethod]
    public async Task CatchInACalledProcess_ReturnsTheChildId()
    {
        // Arrange — root: start → call(child: start → catch → end) → end
        var key = Key();
        var child = CatchProcess("receiver-child", "receiverChildMsg");
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(child.WorkflowId)
            .DeployVersion(child, $"<xml id='{Guid.NewGuid()}'/>");
        var start = new StartEvent("start");
        var call = new CallActivity("call", child.WorkflowId, [], []);
        var end = new EndEvent("end");
        var root = new WorkflowDefinition
        {
            WorkflowId = "receiver-call-root",
            Activities = [start, call, end],
            SequenceFlows = [new SequenceFlow("f1", start, call), new SequenceFlow("f2", call, end)]
        };
        var rootId = await Start(root, key);
        var running = await WaitForCondition(rootId,
            s => s.ActiveActivities.Any(a => a.ActivityId == "call" && a.ChildWorkflowInstanceId is not null));
        var childId = running.ActiveActivities.Single(a => a.ActivityId == "call").ChildWorkflowInstanceId!.Value;

        // Act
        var result = await SendWhenSubscribed("receiverChildMsg", key);

        // Assert
        AssertCorrelatedTo(childId, result);
        Assert.AreNotEqual(rootId, childId);
    }

    [TestMethod]
    public async Task BoundaryOnATask_ReturnsTheInstanceId()
    {
        // Arrange — start → task(+message boundary → handled → handledEnd) → end
        var key = Key();
        var start = new StartEvent("start");
        var task = new TaskActivity("task1");
        var boundary = new MessageBoundaryEvent("onMsg", "task1", "msg1");
        var handled = new TaskActivity("handled");
        var end = new EndEvent("end");
        var handledEnd = new EndEvent("handledEnd");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "receiver-boundary",
            Activities = [start, task, boundary, handled, end, handledEnd],
            SequenceFlows =
            [
                new SequenceFlow("f1", start, task),
                new SequenceFlow("f2", task, end),
                new SequenceFlow("f3", boundary, handled),
                new SequenceFlow("f4", handled, handledEnd)
            ],
            Messages = [new MessageDefinition("msg1", "receiverBoundaryMsg", "orderId")]
        };
        var instanceId = await Start(workflow, key);

        // Act
        var result = await SendWhenSubscribed("receiverBoundaryMsg", key);

        // Assert
        AssertCorrelatedTo(instanceId, result);
        await WaitForCondition(instanceId, s => s.ActiveActivityIds.Contains("handled"));
    }

    [TestMethod]
    public async Task EventSubProcess_ReturnsTheInstanceId()
    {
        // Arrange — start → task → end, with an interrupting message event sub-process
        var key = Key();
        var start = new StartEvent("start");
        var task = new TaskActivity("task1");
        var end = new EndEvent("end");
        var msgStart = new MessageStartEvent("esp_start", "msg1");
        var espEnd = new EndEvent("esp_end");
        var esp = new EventSubProcess("esp")
        {
            Activities = [msgStart, espEnd],
            SequenceFlows = [new SequenceFlow("esp_f1", msgStart, espEnd)],
            IsInterrupting = true
        };
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "receiver-esp",
            Activities = [start, task, end, esp],
            SequenceFlows = [new SequenceFlow("f1", start, task), new SequenceFlow("f2", task, end)],
            Messages = [new MessageDefinition("msg1", "receiverEspMsg", "orderId")]
        };
        var instanceId = await Start(workflow, key);

        // Act
        var result = await SendWhenSubscribed("receiverEspMsg", key);

        // Assert
        AssertCorrelatedTo(instanceId, result);
        Assert.IsTrue((await WaitForCondition(instanceId, s => s.IsCompleted)).IsCompleted);
    }

    [TestMethod]
    public async Task RepeatWithTheSameIdempotencyKey_ReturnsTheSameId()
    {
        // Arrange
        var key = Key();
        var instanceId = await Start(CatchProcess("receiver-dedup", "receiverDedupMsg"), key);

        // Act — the first send consumes the subscription; the repeat is answered from the record
        var first = await SendWhenSubscribed("receiverDedupMsg", key, idempotencyKey: "pay-1");
        var repeat = await CommandService.SendMessage("receiverDedupMsg", key, new ExpandoObject(),
            idempotencyKey: "pay-1");

        // Assert
        AssertCorrelatedTo(instanceId, first);
        AssertCorrelatedTo(instanceId, repeat);
    }

    [TestMethod]
    public async Task UnmatchedSend_IsNotCorrelated()
    {
        // Act — no subscriber and no message start event
        var result = await CommandService.SendMessage("receiverNobodyMsg", Key(), new ExpandoObject());

        // Assert
        Assert.IsFalse(result.Delivered);
        Assert.IsFalse(result.Correlated);
        Assert.IsNull(result.WorkflowInstanceIds);
    }

    private static void AssertCorrelatedTo(Guid expected, SendMessageResult result)
    {
        Assert.IsTrue(result.Delivered);
        Assert.IsTrue(result.Correlated);
        CollectionAssert.AreEqual(new[] { expected }, result.WorkflowInstanceIds);
    }

    /// <summary>
    /// Sends until the subscription is registered (an effect that can land after the start returns).
    /// With no message start event deployed, a send before that is "not delivered" and changes nothing.
    /// </summary>
    private async Task<SendMessageResult> SendWhenSubscribed(string messageName, string key,
        string? idempotencyKey = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var result = await CommandService.SendMessage(messageName, key, new ExpandoObject(),
                idempotencyKey: idempotencyKey);
            if (result.Delivered || DateTime.UtcNow >= deadline)
                return result;
            await Task.Delay(50);
        }
    }

    /// <summary>start → message catch (correlated by orderId) → end.</summary>
    private static WorkflowDefinition CatchProcess(string workflowId, string messageName)
    {
        var start = new StartEvent("start");
        var wait = new MessageIntermediateCatchEvent("wait", "msg1");
        var end = new EndEvent("end");
        return new WorkflowDefinition
        {
            WorkflowId = workflowId,
            Activities = [start, wait, end],
            SequenceFlows = [new SequenceFlow("f1", start, wait), new SequenceFlow("f2", wait, end)],
            Messages = [new MessageDefinition("msg1", messageName, "orderId")]
        };
    }

    private async Task<Guid> Start(WorkflowDefinition workflow, string orderId)
    {
        var instance = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        dynamic variables = new ExpandoObject();
        variables.orderId = orderId;
        await instance.StartWorkflow(workflow, variables: (ExpandoObject)variables);
        return instance.GetPrimaryKey();
    }

    private static string Key() => $"order-{Guid.NewGuid():N}";
}
