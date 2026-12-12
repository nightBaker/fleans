namespace Fleans.Domain.Tests;

[TestClass]
public class ProcessDefinitionIdTests
{
    [TestMethod]
    [DataRow("payment_v3:4:20261211T101010.0000000Z", 4)]
    [DataRow("payment_v3:12:20261211T101010.0000000Z-2", 12)]
    [DataRow("ns:proc:1:20261211T101010.0000000Z", 1)]
    public void Version_is_read_from_a_composite_id(string processDefinitionId, int expected)
    {
        // Act
        var version = ProcessDefinition.TryExtractVersionFromId(processDefinitionId);

        // Assert
        Assert.AreEqual(expected, version);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("payment_v3")]
    [DataRow("payment_v3:4")]
    public void Version_is_null_for_an_absent_or_malformed_id(string? processDefinitionId)
    {
        // Act
        var version = ProcessDefinition.TryExtractVersionFromId(processDefinitionId);

        // Assert
        Assert.IsNull(version);
    }

    [TestMethod]
    public void Key_and_version_split_the_same_id()
    {
        // Arrange
        const string id = "ns:proc:7:20261211T101010.0000000Z";

        // Act
        var key = ProcessDefinition.ExtractKeyFromId(id);
        var version = ProcessDefinition.TryExtractVersionFromId(id);

        // Assert
        Assert.AreEqual("ns:proc", key);
        Assert.AreEqual(7, version);
    }
}
