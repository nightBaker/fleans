using Fleans.Domain.States;

namespace Fleans.Domain.Tests;

[TestClass]
public class SignalCorrelationStateTests
{
    private static readonly Guid HostId = Guid.NewGuid();

    private static SignalSubscription Sub(Guid instanceId, string activityId)
        => new(instanceId, activityId, HostId);

    [TestMethod]
    public void AddSubscription_SameActivityOnAnotherActivityInstance_IsKeptAsItsOwn()
    {
        // Arrange — iterations of a multi-instance body share the ActivityId (#853)
        var state = new SignalCorrelationState();
        var instanceId = Guid.NewGuid();

        // Act
        var first = state.AddSubscription(new SignalSubscription(instanceId, "wait", Guid.NewGuid()));
        var second = state.AddSubscription(new SignalSubscription(instanceId, "wait", Guid.NewGuid()));

        // Assert
        Assert.IsTrue(first);
        Assert.IsTrue(second);
        Assert.AreEqual(2, state.Subscriptions.Count);
    }

    [TestMethod]
    public void AddSubscription_RecordsItInChangeSet()
    {
        var state = new SignalCorrelationState();
        var sub = Sub(Guid.NewGuid(), "a");

        Assert.IsTrue(state.AddSubscription(sub));

        CollectionAssert.AreEqual(new[] { sub }, state.Subscriptions.ToList());
        CollectionAssert.AreEqual(new[] { sub }, state.AddedSubscriptions.ToList());
        Assert.AreEqual(0, state.RemovedSubscriptionKeys.Count);
        Assert.IsFalse(state.SubscriptionsCleared);
    }

    [TestMethod]
    public void AddSubscription_DuplicateKey_ReturnsFalseAndChangesNothing()
    {
        var state = new SignalCorrelationState();
        var instanceId = Guid.NewGuid();
        state.AddSubscription(Sub(instanceId, "a"));
        state.AcceptChanges();

        Assert.IsFalse(state.AddSubscription(Sub(instanceId, "a")));

        Assert.AreEqual(1, state.Subscriptions.Count);
        Assert.AreEqual(0, state.AddedSubscriptions.Count);
    }

    [TestMethod]
    public void RemoveSubscription_RecordsKey()
    {
        var state = new SignalCorrelationState();
        var instanceId = Guid.NewGuid();
        state.AddSubscription(Sub(instanceId, "a"));
        state.AcceptChanges();

        Assert.IsTrue(state.RemoveSubscription(instanceId, "a", HostId));

        Assert.AreEqual(0, state.Subscriptions.Count);
        CollectionAssert.AreEqual(new[] { (instanceId, "a", HostId) }, state.RemovedSubscriptionKeys.ToList());
    }

    [TestMethod]
    public void RemoveSubscription_Unknown_ReturnsFalseAndRecordsNothing()
    {
        var state = new SignalCorrelationState();

        Assert.IsFalse(state.RemoveSubscription(Guid.NewGuid(), "a", HostId));

        Assert.AreEqual(0, state.RemovedSubscriptionKeys.Count);
    }

    [TestMethod]
    public void RemoveSubscription_OfUnwrittenAdd_DropsTheAdd()
    {
        var state = new SignalCorrelationState();
        var instanceId = Guid.NewGuid();
        state.AddSubscription(Sub(instanceId, "a"));

        state.RemoveSubscription(instanceId, "a", HostId);

        Assert.AreEqual(0, state.AddedSubscriptions.Count);
    }

    [TestMethod]
    public void TakeAllSubscriptions_ReturnsAllAndMarksCleared()
    {
        var state = new SignalCorrelationState();
        state.AddSubscription(Sub(Guid.NewGuid(), "a"));
        state.AddSubscription(Sub(Guid.NewGuid(), "b"));
        state.AcceptChanges();
        state.RemoveSubscription(state.Subscriptions[0].WorkflowInstanceId, "a", HostId);

        var taken = state.TakeAllSubscriptions();

        Assert.AreEqual(1, taken.Count);
        Assert.AreEqual(0, state.Subscriptions.Count);
        Assert.IsTrue(state.SubscriptionsCleared);
        Assert.AreEqual(0, state.AddedSubscriptions.Count);
        Assert.AreEqual(0, state.RemovedSubscriptionKeys.Count);
    }

    [TestMethod]
    public void AcceptChanges_ForgetsChangeSet_KeepsSubscriptions()
    {
        var state = new SignalCorrelationState();
        state.AddSubscription(Sub(Guid.NewGuid(), "a"));
        state.TakeAllSubscriptions();
        state.AddSubscription(Sub(Guid.NewGuid(), "b"));

        state.AcceptChanges();

        Assert.AreEqual(1, state.Subscriptions.Count);
        Assert.AreEqual(0, state.AddedSubscriptions.Count);
        Assert.AreEqual(0, state.RemovedSubscriptionKeys.Count);
        Assert.IsFalse(state.SubscriptionsCleared);
    }

    [TestMethod]
    public void TakeSubscriptions_TakesTheMatches_AndRecordsOnlyTheirKeys()
    {
        // Arrange — one stored subscription of each process, and one not yet stored
        var state = new SignalCorrelationState();
        var orders = new SignalSubscription(Guid.NewGuid(), "a", Guid.NewGuid()) { ProcessDefinitionKey = "orders" };
        var billing = new SignalSubscription(Guid.NewGuid(), "a", Guid.NewGuid()) { ProcessDefinitionKey = "billing" };
        state.AddSubscription(orders);
        state.AddSubscription(billing);
        state.AcceptChanges();
        var pending = new SignalSubscription(Guid.NewGuid(), "a", Guid.NewGuid()) { ProcessDefinitionKey = "orders" };
        state.AddSubscription(pending);

        // Act
        var taken = state.TakeSubscriptions(s => s.ProcessDefinitionKey == "orders");

        // Assert
        CollectionAssert.AreEqual(new[] { orders, pending }, taken);
        Assert.AreSame(billing, state.Subscriptions.Single());
        Assert.HasCount(2, state.RemovedSubscriptionKeys);
        Assert.IsEmpty(state.AddedSubscriptions);
        Assert.IsFalse(state.SubscriptionsCleared);
    }

    [TestMethod]
    public void TakeSubscriptions_WhenAllMatch_IsRecordedAsAClear()
    {
        // Arrange
        var state = new SignalCorrelationState();
        state.AddSubscription(new SignalSubscription(Guid.NewGuid(), "a", Guid.NewGuid()));
        state.AcceptChanges();

        // Act
        var taken = state.TakeSubscriptions(_ => true);

        // Assert
        Assert.HasCount(1, taken);
        Assert.IsTrue(state.SubscriptionsCleared);
        Assert.IsEmpty(state.RemovedSubscriptionKeys);
    }
}
