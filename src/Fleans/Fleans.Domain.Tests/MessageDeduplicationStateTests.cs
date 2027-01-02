using Fleans.Domain.States;

namespace Fleans.Domain.Tests;

[TestClass]
public class MessageDeduplicationStateTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void NewState_IsNotRecorded()
    {
        Assert.IsFalse(new MessageDeduplicationState().IsRecorded(At));
    }

    [TestMethod]
    public void StartedRecord_CountsUntilTheWindowEnds()
    {
        // Arrange
        var state = new MessageDeduplicationState();
        var instanceId = Guid.NewGuid();

        // Act
        state.PlanStarts([new PlannedStart("order-process", instanceId)], At);
        state.CompleteStarts([instanceId]);

        // Assert
        Assert.AreEqual(MessageDeduplicationStatus.Started, state.Status);
        CollectionAssert.AreEqual(new[] { instanceId }, state.StartedInstanceIds);
        Assert.IsTrue(state.IsRecorded(At + MessageDeduplicationState.Window - TimeSpan.FromSeconds(1)));
        Assert.IsFalse(state.IsRecorded(At + MessageDeduplicationState.Window));
    }

    [TestMethod]
    public void PlannedRecord_IsRecordedAsStarting()
    {
        var state = new MessageDeduplicationState();

        state.PlanStarts([new PlannedStart("order-process", Guid.NewGuid())], At);

        Assert.AreEqual(MessageDeduplicationStatus.Starting, state.Status);
        Assert.IsTrue(state.IsRecorded(At));
    }

    [TestMethod]
    public void CompleteStarts_WithNoInstance_DropsTheRecord()
    {
        // Arrange
        var state = new MessageDeduplicationState();
        state.PlanStarts([new PlannedStart("order-process", Guid.NewGuid())], At);

        // Act
        state.CompleteStarts([]);

        // Assert
        Assert.AreEqual(MessageDeduplicationStatus.None, state.Status);
        Assert.IsFalse(state.IsRecorded(At));
        Assert.IsEmpty(state.PlannedStarts);
    }

    [TestMethod]
    public void RecordCorrelated_AfterAnExpiredStart_ReplacesIt()
    {
        // Arrange
        var state = new MessageDeduplicationState();
        var instanceId = Guid.NewGuid();
        state.PlanStarts([new PlannedStart("order-process", instanceId)], At);
        state.CompleteStarts([instanceId]);
        var later = At + MessageDeduplicationState.Window;
        var receiverId = Guid.NewGuid();

        // Act
        state.RecordCorrelated(later, receiverId, "payments");

        // Assert
        Assert.AreEqual(MessageDeduplicationStatus.Correlated, state.Status);
        Assert.AreEqual(later, state.ReceivedAt);
        Assert.AreEqual(receiverId, state.CorrelatedInstanceId);
        Assert.AreEqual("payments", state.CorrelatedProcessDefinitionKey);
        Assert.IsEmpty(state.StartedInstanceIds);
    }

    [TestMethod]
    public void DeliveryWindowStart_AfterAFailedDelivery_IsThatAttemptUntilTheWindowEnds()
    {
        // Arrange
        var state = new MessageDeduplicationState();
        var fresh = state.DeliveryWindowStart(At);

        // Act
        state.RecordFailedDelivery(At);

        // Assert — a repeat names the same delivery; after the window the key is a new message (#1155)
        Assert.AreEqual(At, fresh);
        Assert.IsFalse(state.IsRecorded(At));
        Assert.AreEqual(At, state.DeliveryWindowStart(At + TimeSpan.FromMinutes(5)));
        var later = At + MessageDeduplicationState.Window;
        Assert.AreEqual(later, state.DeliveryWindowStart(later));
    }

    [TestMethod]
    public void DeliveryWindowStart_AfterAnExpiredDelivery_IsNow()
    {
        var state = new MessageDeduplicationState();
        state.RecordCorrelated(At, Guid.NewGuid(), "payments");
        var later = At + MessageDeduplicationState.Window + TimeSpan.FromMinutes(1);

        Assert.AreEqual(later, state.DeliveryWindowStart(later));
    }

    [TestMethod]
    public void PlanStarts_WithNoProcess_Throws()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new MessageDeduplicationState().PlanStarts([], At));
    }

    [TestMethod]
    public void CompleteStarts_WithoutAPlan_Throws()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => new MessageDeduplicationState().CompleteStarts([Guid.NewGuid()]));
    }

    [TestMethod]
    public void RecordedProcesses_AreTheReceiver_OrEveryPlannedStart()
    {
        // Arrange
        var correlated = new MessageDeduplicationState();
        var started = new MessageDeduplicationState();
        var orders = new PlannedStart("orders", Guid.NewGuid());

        // Act — billing was planned but did not start
        correlated.RecordCorrelated(At, Guid.NewGuid(), "billing");
        started.PlanStarts([orders, new PlannedStart("billing", Guid.NewGuid())], At);
        started.CompleteStarts([orders.InstanceId]);

        // Assert
        CollectionAssert.AreEqual(new[] { "billing" }, correlated.RecordedProcessDefinitionKeys.ToList());
        CollectionAssert.AreEqual(new[] { "orders", "billing" }, started.RecordedProcessDefinitionKeys.ToList());
    }
}
