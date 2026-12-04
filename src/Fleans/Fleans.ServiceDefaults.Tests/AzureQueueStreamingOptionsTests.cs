using Fleans.Streaming.AzureQueue;
using Microsoft.Extensions.Configuration;

namespace Fleans.ServiceDefaults.Tests;

/// <summary>
/// The Azure Queue list is read the way <c>AddAzureQueueStreaming</c> reads it: a configured list
/// replaces the eight default queues instead of being appended to them (#1114).
/// </summary>
[TestClass]
public class AzureQueueStreamingOptionsTests
{
    [TestMethod]
    public void Uses_the_eight_default_queues_when_none_are_configured()
    {
        // Arrange
        var section = new ConfigurationBuilder().AddInMemoryCollection().Build()
            .GetSection("Fleans:Streaming:AzureQueue");

        // Act
        var names = (section.Get<AzureQueueStreamingOptions>() ?? new()).GetQueueNames();

        // Assert
        CollectionAssert.AreEqual(
            Enumerable.Range(0, 8).Select(i => $"fleans-stream-{i}").ToList(), names.ToList());
    }

    [TestMethod]
    public void A_configured_list_replaces_the_defaults()
    {
        // Arrange
        var section = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Fleans:Streaming:AzureQueue:QueueNames:0"] = "orders-0",
                ["Fleans:Streaming:AzureQueue:QueueNames:1"] = "orders-1",
            })
            .Build()
            .GetSection("Fleans:Streaming:AzureQueue");

        // Act
        var names = (section.Get<AzureQueueStreamingOptions>() ?? new()).GetQueueNames();

        // Assert
        CollectionAssert.AreEqual(new List<string> { "orders-0", "orders-1" }, names.ToList());
    }
}
