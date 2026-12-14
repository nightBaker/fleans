namespace Fleans.Domain.Tests;

[TestClass]
public class MessageCorrelationValueTests
{
    [TestMethod]
    public void Composite_SortsByName_SoTheOrderDoesNotMatter()
    {
        // Arrange
        var bpmnOrder = new[] { KeyValuePair.Create("signActionId", "s-1"), KeyValuePair.Create("businessId", "B") };
        var senderOrder = new[] { KeyValuePair.Create("businessId", "B"), KeyValuePair.Create("signActionId", "s-1") };

        // Act
        var a = MessageCorrelationValue.Composite(bpmnOrder);
        var b = MessageCorrelationValue.Composite(senderOrder);

        // Assert
        Assert.AreEqual("businessId=B&signActionId=s-1", a);
        Assert.AreEqual(a, b);
    }

    [TestMethod]
    public void Composite_EscapesSeparatorsInValues()
    {
        // Act
        var value = MessageCorrelationValue.Composite([KeyValuePair.Create("a", "1&b=2"), KeyValuePair.Create("c", "/")]);

        // Assert — one pair per name, nothing a value holds can split it
        Assert.AreEqual("a=1%26b%3D2&c=%2F", value);
    }

    [TestMethod]
    public void Single_NeverEqualsAComposite()
    {
        // Act
        var single = MessageCorrelationValue.Single("businessId=B&signActionId=s-1");
        var composite = MessageCorrelationValue.Composite(
            [KeyValuePair.Create("businessId", "B"), KeyValuePair.Create("signActionId", "s-1")]);

        // Assert
        Assert.AreNotEqual(composite, single);
        Assert.IsFalse(single.Contains('=') || single.Contains('&'));
    }

    [TestMethod]
    public void Composite_RejectsBlankAndRepeatedNames()
    {
        // Act + Assert
        Assert.ThrowsExactly<ArgumentException>(() => MessageCorrelationValue.Composite([]));
        Assert.ThrowsExactly<ArgumentException>(() => MessageCorrelationValue.Composite([KeyValuePair.Create("a", " ")]));
        Assert.ThrowsExactly<ArgumentException>(() => MessageCorrelationValue.Composite([KeyValuePair.Create(" ", "1")]));
        Assert.ThrowsExactly<ArgumentException>(() => MessageCorrelationValue.Composite(
            [KeyValuePair.Create("a", "1"), KeyValuePair.Create("a", "2")]));
    }

    [TestMethod]
    [DataRow("orderId", new[] { "orderId" })]
    [DataRow("= orderId", new[] { "orderId" })]
    [DataRow("= businessId, signActionId", new[] { "businessId", "signActionId" })]
    [DataRow(" a ,b ", new[] { "a", "b" })]
    public void ParseNames_SplitsOnCommas(string expression, string[] expected)
    {
        // Act
        var names = MessageCorrelationValue.ParseNames(expression);

        // Assert
        CollectionAssert.AreEqual(expected, names.ToArray());
    }
}
