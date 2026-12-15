using Fleans.Application.Grains;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;
using System.Dynamic;

namespace Fleans.Application.Tests;

/// <summary>
/// An interrupting multiple boundary event (message + signal + timer) on a task: whichever definition fires first
/// interrupts the task and takes the boundary path once, and the other definitions are released, so a later
/// message or signal reaches nobody. A non-interrupting one fires on every message or signal while the task is
/// active, and releases them all when the task completes (#1138).
/// </summary>
[TestClass]
public class MultipleBoundaryEventTests : WorkflowTestBase
{
    private const string MessageName = "multiBoundaryCancel";

    [TestMethod]
    public async Task MessageFiresFirst_InterruptsTheTask_AndReleasesTheSignalAndTimer()
    {
        var run = await Start();

        Assert.IsTrue(await DeliverMessageWhenSubscribed(MessageName, run.OrderId));

        await AssertBoundaryTakenOnce(run, messageReleased: true);
    }

    [TestMethod]
    public async Task SignalFiresFirst_InterruptsTheTask_AndReleasesTheMessageAndTimer()
    {
        var run = await Start();

        Assert.AreEqual(1, await BroadcastSignalWhenSubscribed(run.SignalName));

        await AssertBoundaryTakenOnce(run, messageReleased: false);
    }

    [TestMethod]
    public async Task TimerFiresFirst_InterruptsTheTask_AndReleasesTheMessageAndSignal()
    {
        var run = await Start();

        await run.Instance.HandleTimerFired("anyEvent", run.TaskInstanceId);

        await AssertBoundaryTakenOnce(run, messageReleased: false);
    }

    [TestMethod]
    public async Task NonInterrupting_FiresOnEveryMessageAndSignal_WhileTheTaskIsActive()
    {
        // Arrange — start → task1 → end; non-interrupting multiple boundary (two messages, one signal) on task1.
        var orderId = $"order-{Guid.NewGuid():N}";
        var signalName = $"multiBoundaryUpdate-{Guid.NewGuid():N}";
        var task = new TaskActivity("task1");
        var boundary = new MultipleBoundaryEvent("anyUpdate", "task1",
            [new MessageEventDef("msgA"), new MessageEventDef("msgB"), new SignalEventDef("sig1")],
            IsInterrupting: false);
        var start = new StartEvent("start");
        var end = new EndEvent("end");
        var record = new TaskActivity("record");
        var recordEnd = new EndEvent("record_end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "multiple-boundary-non-interrupting",
            Activities = [start, task, end, boundary, record, recordEnd],
            SequenceFlows =
            [
                new SequenceFlow("f1", start, task),
                new SequenceFlow("f2", task, end),
                new SequenceFlow("f3", boundary, record),
                new SequenceFlow("f4", record, recordEnd)
            ],
            Messages =
            [
                new MessageDefinition("msgA", "multiBoundaryUpdateA", "orderId"),
                new MessageDefinition("msgB", "multiBoundaryUpdateB", "orderId")
            ],
            Signals = [new SignalDefinition("sig1", signalName)]
        };
        var instance = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = instance.GetPrimaryKey();
        dynamic vars = new ExpandoObject();
        vars.orderId = orderId;
        await instance.StartWorkflow(workflow, variables: (ExpandoObject)vars);
        var messageA = Cluster.GrainFactory.GetGrain<IMessageCorrelationGrain>(
            MessageCorrelationKey.Build("multiBoundaryUpdateA", orderId));
        var messageB = Cluster.GrainFactory.GetGrain<IMessageCorrelationGrain>(
            MessageCorrelationKey.Build("multiBoundaryUpdateB", orderId));

        // Act — message A twice, then the signal twice.
        Assert.IsTrue(await DeliverMessageWhenSubscribed("multiBoundaryUpdateA", orderId), "first message A");
        Assert.IsNotNull(await messageA.DeliverMessage(new ExpandoObject()), "second message A");
        Assert.AreEqual(1, await BroadcastSignalWhenSubscribed(signalName), "first signal");
        await WaitForCondition(instanceId, s => s.ActiveActivities.Count(a => a.ActivityId == "record") == 3);
        Assert.AreEqual(1, await BroadcastSignalWhenSubscribed(signalName, timeoutMs: 5000), "second signal");

        // Assert — every trigger took the boundary path and the task is still active.
        var running = await WaitForCondition(instanceId,
            s => s.ActiveActivities.Count(a => a.ActivityId == "record") == 4, timeoutMs: 5000);
        Assert.AreEqual(4, running.ActiveActivities.Count(a => a.ActivityId == "record"), "one path per trigger");
        Assert.IsTrue(running.ActiveActivityIds.Contains("task1"), "the task keeps running");

        // Completing the task releases every definition: message B was never delivered, A was re-armed.
        await instance.CompleteActivity("task1", new ExpandoObject());
        await WaitForCondition(instanceId, s => s.CompletedActivityIds.Contains("end"));
        Assert.IsNull(await messageA.DeliverMessage(new ExpandoObject()), "message A is released");
        Assert.IsNull(await messageB.DeliverMessage(new ExpandoObject()), "message B is released");
        Assert.AreEqual(0, await BroadcastSignal(signalName), "the signal is released");
    }

    private sealed record Run(IWorkflowInstanceGrain Instance, Guid InstanceId, Guid TaskInstanceId, string OrderId, string SignalName);

    /// <summary>start → task1 → end; interrupting multiple boundary anyEvent (message, signal, 30 min timer) on task1 → recovery → recovery_end.</summary>
    private async Task<Run> Start()
    {
        var orderId = $"order-{Guid.NewGuid():N}";
        var signalName = $"multiBoundaryAbort-{Guid.NewGuid():N}";
        var start = new StartEvent("start");
        var task = new TaskActivity("task1");
        var end = new EndEvent("end");
        var boundary = new MultipleBoundaryEvent("anyEvent", "task1",
        [
            new MessageEventDef("msg1"),
            new SignalEventDef("sig1"),
            new TimerEventDef(new TimerDefinition(TimerType.Duration, "PT30M"))
        ]);
        var recovery = new TaskActivity("recovery");
        var recoveryEnd = new EndEvent("recovery_end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "multiple-boundary",
            Activities = [start, task, end, boundary, recovery, recoveryEnd],
            SequenceFlows =
            [
                new SequenceFlow("f1", start, task),
                new SequenceFlow("f2", task, end),
                new SequenceFlow("f3", boundary, recovery),
                new SequenceFlow("f4", recovery, recoveryEnd)
            ],
            Messages = [new MessageDefinition("msg1", MessageName, "orderId")],
            Signals = [new SignalDefinition("sig1", signalName)]
        };
        var instance = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        dynamic vars = new ExpandoObject();
        vars.orderId = orderId;
        await instance.StartWorkflow(workflow, variables: (ExpandoObject)vars);
        var running = await WaitForCondition(instance.GetPrimaryKey(), s => s.ActiveActivityIds.Contains("task1"));
        var taskInstanceId = running.ActiveActivities.Single(a => a.ActivityId == "task1").ActivityInstanceId;
        return new Run(instance, instance.GetPrimaryKey(), taskInstanceId, orderId, signalName);
    }

    private async Task AssertBoundaryTakenOnce(Run run, bool messageReleased)
    {
        var recovering = await WaitForCondition(run.InstanceId, s => s.ActiveActivityIds.Contains("recovery"));
        Assert.IsTrue(recovering.CompletedActivities.Single(a => a.ActivityId == "task1").IsCancelled, "the task is interrupted");

        // The definitions that did not fire are released: a late message or signal reaches nobody.
        if (!messageReleased)
        {
            var late = await Cluster.GrainFactory
                .GetGrain<IMessageCorrelationGrain>(MessageCorrelationKey.Build(MessageName, run.OrderId))
                .DeliverMessage(new ExpandoObject()) is not null;
            Assert.IsFalse(late, "the message subscription is released");
        }
        Assert.AreEqual(0, await BroadcastSignal(run.SignalName), "the signal subscription is released");

        await run.Instance.CompleteActivity("recovery", new ExpandoObject());
        var done = await WaitForCondition(run.InstanceId, s => s.IsCompleted);
        Assert.AreEqual(1, done.CompletedActivityIds.Count(id => id == "anyEvent"), "the boundary fires once");
        Assert.AreEqual(1, done.CompletedActivityIds.Count(id => id == "recovery_end"));
        CollectionAssert.DoesNotContain(done.CompletedActivityIds, "end");
    }
}
