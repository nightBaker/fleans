using Fleans.Domain.States;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;

namespace Fleans.Persistence.Tests;

[TestClass]
public class WorkflowSnapshotSerializationTests
{
    [TestMethod]
    public void Snapshot_UnusedCollectionsStayLazyAcrossRoundTrip()
    {
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();
        var state = new WorkflowInstanceState();
        state.Initialize(Guid.NewGuid(), "process:1", Guid.NewGuid(), DateTimeOffset.UtcNow);
        state.RecordAppliedOperation("existing", null);

        var bytes = serializer.SerializeToArray(state);
        var restored = serializer.Deserialize<WorkflowInstanceState>(bytes);

        Assert.IsTrue(restored.TryGetAppliedOperation("existing", out _));
        CollectionAssert.AreEqual(bytes, serializer.SerializeToArray(restored));

        // Accessing an unused collection explicitly should now add it to the snapshot.
        // If either serialization or deserialization had initialized it, the size would not change.
        Assert.IsEmpty(restored.UserTasks);
        Assert.IsGreaterThan(bytes.Length, serializer.SerializeToArray(restored).Length);
        CollectionAssert.AreEqual(bytes, serializer.SerializeToArray(state));
    }
}
