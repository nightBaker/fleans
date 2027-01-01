using Fleans.Application.Grains;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;
using System.Dynamic;

namespace Fleans.Application.Tests;

/// <summary>
/// #1258 — a message listener unsubscribes from the key it subscribed with, and only from its own
/// subscription: a correlation variable that changes while it waits must neither leave its
/// subscription behind nor remove the subscription of another instance that waits on the new value.
/// </summary>
[TestClass]
public class MessageSubscriptionKeyTests : WorkflowTestBase
{
    private const string MessageName = "cancelOrder";

    [TestMethod]
    public async Task BoundaryMessage_CorrelationVariableChangedWhileItsHostRuns_FreesItsOwnKey_AndKeepsAnotherInstancesSubscription()
    {
        // Arrange — A's sub-process waits on k1, B's on k2
        var (k1, k2) = (NewKey(), NewKey());
        var workflow = SubProcessWithMessageBoundary();
        var a = await Start(workflow, k1);
        var b = await Start(workflow, k2);

        // Act — A's inner task rewrites the correlation variable to B's value, and the sub-process completes
        await a.CompleteActivity("innerTask", OrderId(k2));

        // Assert
        Assert.IsTrue((await QueryService.GetStateSnapshot(a.GetPrimaryKey()))!.IsCompleted);
        Assert.AreEqual(b.GetPrimaryKey(), await Deliver(k2), "B must keep its subscription");
        var bDone = await PollForNoActiveActivities(b.GetPrimaryKey());
        Assert.IsTrue(bDone!.CompletedActivities.Any(e => e.ActivityId == "cancelled"), "B's boundary should fire");

        // k1 is free again: another instance can wait on it and gets its message
        var c = await Start(workflow, k1);
        Assert.AreEqual(c.GetPrimaryKey(), await Deliver(k1), "A must not leave its subscription behind");
    }

    [TestMethod]
    public async Task MessageEventSubProcess_CorrelationVariableChangedByTheMainFlow_FreesItsOwnKey_AndKeepsAnotherInstancesSubscription()
    {
        // Arrange — the root listeners of A and B wait on k1 and k2
        var (k1, k2) = (NewKey(), NewKey());
        var workflow = TasksWithMessageEventSubProcess();
        var a = await Start(workflow, k1);
        var b = await Start(workflow, k2);

        // Act — A's main flow rewrites the correlation variable to B's value, then A completes
        await a.CompleteActivity("task1", OrderId(k2));
        await a.CompleteActivity("task2", new ExpandoObject());

        // Assert
        Assert.IsTrue((await QueryService.GetStateSnapshot(a.GetPrimaryKey()))!.IsCompleted);
        Assert.AreEqual(b.GetPrimaryKey(), await Deliver(k2), "B must keep its subscription");
        var bDone = await PollForNoActiveActivities(b.GetPrimaryKey());
        Assert.IsTrue(bDone!.CompletedActivities.Any(e => e.ActivityId == "handlerEnd"), "B's event sub-process should run");

        var c = await Start(workflow, k1);
        Assert.AreEqual(c.GetPrimaryKey(), await Deliver(k1), "A must not leave its subscription behind");
    }

    [TestMethod]
    public async Task BoundaryMessage_OnAKeyAnotherInstanceHolds_FailsItsHost_AndKeepsTheOtherSubscription()
    {
        // Arrange — A waits on the key
        var key = NewKey();
        var workflow = SubProcessWithMessageBoundary();
        var a = await Start(workflow, key);

        // Act — a second instance with the same key: its subscribe is a duplicate
        var duplicate = await Start(workflow, key);

        // Assert — it fails, and its cleanup leaves A's subscription alone
        var failed = await PollForNoActiveActivities(duplicate.GetPrimaryKey());
        Assert.IsNotNull(failed!.CompletedActivities.Single(e => e.ActivityId == "sub").ErrorState);
        Assert.AreEqual(a.GetPrimaryKey(), await Deliver(key), "A must keep its subscription");
    }

    private static string NewKey() => $"order-{Guid.NewGuid():N}";

    private static ExpandoObject OrderId(string value)
    {
        var variables = new ExpandoObject();
        ((IDictionary<string, object?>)variables)["orderId"] = value;
        return variables;
    }

    private async Task<IWorkflowInstanceGrain> Start(IWorkflowDefinition workflow, string orderId)
    {
        var instance = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await instance.StartWorkflow(workflow, variables: OrderId(orderId));
        return instance;
    }

    /// <summary>The id of the instance the message reached, or null.</summary>
    private async Task<Guid?> Deliver(string correlationValue)
        => (await Cluster.GrainFactory
            .GetGrain<IMessageCorrelationGrain>(MessageCorrelationKey.Build(MessageName, correlationValue))
            .DeliverMessage(new ExpandoObject()))?.WorkflowInstanceId;

    /// <summary>
    /// start → sub(innerStart → innerTask → innerEnd) → end, with an interrupting
    /// message boundary on sub, correlated by orderId, leading to the end event "cancelled".
    /// </summary>
    private static WorkflowDefinition SubProcessWithMessageBoundary()
    {
        var start = new StartEvent("start");
        var innerStart = new StartEvent("innerStart");
        var innerTask = new TaskActivity("innerTask");
        var innerEnd = new EndEvent("innerEnd");
        var sub = new SubProcess("sub")
        {
            Activities = [innerStart, innerTask, innerEnd],
            SequenceFlows =
            [
                new SequenceFlow("i1", innerStart, innerTask),
                new SequenceFlow("i2", innerTask, innerEnd)
            ]
        };
        var end = new EndEvent("end");
        var boundary = new MessageBoundaryEvent("cancelBoundary", "sub", "cancelMsgDef");
        var cancelled = new EndEvent("cancelled");

        return new WorkflowDefinition
        {
            WorkflowId = "message-subscription-key-boundary",
            Activities = [start, sub, end, boundary, cancelled],
            SequenceFlows =
            [
                new SequenceFlow("f1", start, sub),
                new SequenceFlow("f2", sub, end),
                new SequenceFlow("f3", boundary, cancelled)
            ],
            Messages = [new MessageDefinition("cancelMsgDef", MessageName, "= orderId")]
        };
    }

    /// <summary>
    /// start → task1 → task2 → end, with an interrupting message event sub-process at the root,
    /// correlated by orderId.
    /// </summary>
    private static WorkflowDefinition TasksWithMessageEventSubProcess()
    {
        var start = new StartEvent("start");
        var task1 = new TaskActivity("task1");
        var task2 = new TaskActivity("task2");
        var end = new EndEvent("end");
        var messageStart = new MessageStartEvent("messageStart", "cancelMsgDef");
        var handlerEnd = new EndEvent("handlerEnd");
        var eventSubProcess = new EventSubProcess("onCancel")
        {
            Activities = [messageStart, handlerEnd],
            SequenceFlows = [new SequenceFlow("h1", messageStart, handlerEnd)],
            IsInterrupting = true
        };

        return new WorkflowDefinition
        {
            WorkflowId = "message-subscription-key-esp",
            Activities = [start, task1, task2, end, eventSubProcess],
            SequenceFlows =
            [
                new SequenceFlow("f1", start, task1),
                new SequenceFlow("f2", task1, task2),
                new SequenceFlow("f3", task2, end)
            ],
            Messages = [new MessageDefinition("cancelMsgDef", MessageName, "= orderId")]
        };
    }
}
