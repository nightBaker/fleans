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

    [TestMethod]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("\t")]
    public void Single_BlankValue_IsEmpty(string value)
    {
        // Act
        var single = MessageCorrelationValue.Single(value);

        // Assert — empty, which no subscription key accepts (#761)
        Assert.AreEqual(string.Empty, single);
    }

    [TestMethod]
    public void ParseComposite_RoundTripsEscapedValues()
    {
        // Arrange
        var value = MessageCorrelationValue.Composite(
            [KeyValuePair.Create("signActionId", "a&b=c/ d"), KeyValuePair.Create("businessId", "ORDER-1")]);

        // Act
        var pairs = MessageCorrelationValue.ParseComposite(value);

        // Assert — the sorted names with their original values
        Assert.IsNotNull(pairs);
        CollectionAssert.AreEqual(
            new[] { KeyValuePair.Create("businessId", "ORDER-1"), KeyValuePair.Create("signActionId", "a&b=c/ d") },
            pairs!.ToArray());
        Assert.AreEqual(value, MessageCorrelationValue.Composite(pairs!));
    }

    [TestMethod]
    public void ParseComposite_SingleValue_IsNull()
    {
        // Act + Assert — a single value never contains '=', even one spelled like a composite
        Assert.IsNull(MessageCorrelationValue.ParseComposite(MessageCorrelationValue.Single("businessId=B&x=1")));
        Assert.IsNull(MessageCorrelationValue.ParseComposite("sign-1"));
    }

    [TestMethod]
    // The same instant, however it is written
    [DataRow("2026-12-18T10:00:00Z", "2026-12-18T10:00:00Z")]
    [DataRow("2026-12-18T10:00:00.000Z", "2026-12-18T10:00:00Z")]
    [DataRow("2026-12-18T15:00:00+05:00", "2026-12-18T10:00:00Z")]
    [DataRow("2026-12-18T10:00:00.25Z", "2026-12-18T10:00:00.25Z")]
    // No offset: no instant to convert
    [DataRow("2026-12-18T10:00:00", "2026-12-18T10:00:00")]
    // Not a date-time for the REST intake either
    [DataRow("2026-12-18", "2026-12-18")]
    [DataRow("at 2026-12-18T10:00:00Z", "at 2026-12-18T10:00:00Z")]
    [DataRow("order-1", "order-1")]
    [DataRow(" ", " ")]
    public void TextOf_String_GivesOneFormForADateTime_AndLeavesOtherTextAlone(string text, string expected)
    {
        // Act
        var result = MessageCorrelationValue.TextOf(text);

        // Assert
        Assert.AreEqual(expected, result);
        Assert.AreEqual(expected, MessageCorrelationValue.TextOf(result), "the text of a text is itself");
    }

    [TestMethod]
    [DataRow("2026-12-18T10:00:00Z")]
    [DataRow("2026-12-18T10:00:00+05:00")]
    [DataRow("2026-12-18T10:00:00.1234567-03:30")]
    [DataRow("2026-12-18T10:00:00")]
    public void TextOf_VariableStoredByTheRestIntake_EqualsTheTextOfTheStringSent(string sent)
    {
        // Arrange — what VariableConverter stores for the string: a DateTime (#1038)
        var stored = ((IDictionary<string, object?>)Newtonsoft.Json.JsonConvert
            .DeserializeObject<System.Dynamic.ExpandoObject>($$"""{ "key": "{{sent}}" }""")!)["key"];

        // Act
        var subscriptionText = MessageCorrelationValue.TextOf(stored);
        var senderText = MessageCorrelationValue.TextOf(sent);

        // Assert
        Assert.IsInstanceOfType<DateTime>(stored);
        Assert.AreEqual(subscriptionText, senderText);
    }

    [TestMethod]
    public void TextOf_DateTimeOffset_GivesTheInstantInUtc()
    {
        // Act
        var result = MessageCorrelationValue.TextOf(new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.FromHours(5)));

        // Assert
        Assert.AreEqual("2026-12-18T10:00:00Z", result);
    }

    [TestMethod]
    public void TextOf_DoesNotDependOnTheCulture()
    {
        // Arrange
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ru-RU");
        try
        {
            // Act
            var number = MessageCorrelationValue.TextOf(1.5);
            var date = MessageCorrelationValue.TextOf(new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc));

            // Assert — ru-RU would give "1,5" and "18.12.2026 10:00:00"
            Assert.AreEqual("1.5", number);
            Assert.AreEqual("2026-12-18T10:00:00Z", date);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [TestMethod]
    public void TextOf_OtherValues_GiveTheirText()
    {
        // Act + Assert
        Assert.AreEqual("42", MessageCorrelationValue.TextOf(42L));
        Assert.AreEqual("True", MessageCorrelationValue.TextOf(true));
        Assert.AreEqual(string.Empty, MessageCorrelationValue.TextOf(null));
    }
}
