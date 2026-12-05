using System.Net;
using Microsoft.AspNetCore.Http;

namespace Fleans.Api.Tests;

[TestClass]
public class RateLimitPartitionKeyTests
{
    [TestMethod]
    public void Authenticated_callers_behind_one_address_get_separate_partitions()
    {
        // Arrange
        var alice = UserIdResolverTests.Authenticated(("sub", "alice-id"));
        var bob = UserIdResolverTests.Authenticated(("sub", "bob-id"));
        alice.Connection.RemoteIpAddress = bob.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1");

        // Act
        var aliceKey = RateLimitPartitionKey.For(alice);
        var bobKey = RateLimitPartitionKey.For(bob);

        // Assert
        Assert.AreEqual("sub:alice-id", aliceKey);
        Assert.AreNotEqual(aliceKey, bobKey);
    }

    [TestMethod]
    public void Anonymous_caller_is_partitioned_by_remote_address()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1");

        // Act
        var key = RateLimitPartitionKey.For(context);

        // Assert
        Assert.AreEqual("ip:10.0.0.1", key);
    }
}
