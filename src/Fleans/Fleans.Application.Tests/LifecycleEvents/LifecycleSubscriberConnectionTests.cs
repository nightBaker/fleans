using Fleans.Application.LifecycleEvents;
using Fleans.Application.LifecycleEvents.Grpc;

namespace Fleans.Application.Tests.LifecycleEvents;

[TestClass]
public class LifecycleSubscriberConnectionTests
{
    private static WorkflowLifecycleEvent Event(long sequence) =>
        new(LifecycleEventType.WorkflowCompleted, Guid.NewGuid(), "p", null, null, DateTimeOffset.UnixEpoch, sequence);

    [TestMethod]
    public async Task Events_before_Subscribed_are_dropped_and_the_rest_follow_it_in_order()
    {
        // Arrange
        var connection = new LifecycleSubscriberConnection(capacity: 10);

        // Act
        await connection.OnEvents([Event(1)]);
        var announced = connection.Announce();
        await connection.OnEvents([Event(2), Event(3)]);
        connection.Close();

        // Assert
        Assert.IsTrue(announced);
        var messages = await connection.Messages.ReadAllAsync().ToListAsync();
        Assert.HasCount(3, messages);
        Assert.IsNotNull(messages[0].Subscribed);
        CollectionAssert.AreEqual(new long[] { 2, 3 }, messages.Skip(1).Select(m => m.Event.Sequence).ToArray());
        Assert.AreEqual(0, connection.Dropped);
    }

    [TestMethod]
    public async Task A_full_queue_drops_and_counts_events_and_refuses_Subscribed()
    {
        // Arrange
        var full = new LifecycleSubscriberConnection(capacity: 1);
        Assert.IsTrue(full.Announce());

        // Act
        await full.OnEvents([Event(1), Event(2)]);
        var blocked = new LifecycleSubscriberConnection(capacity: 1);
        blocked.Heartbeat();

        // Assert
        Assert.AreEqual(2, full.Dropped);
        Assert.IsFalse(blocked.Announce());
    }
}
