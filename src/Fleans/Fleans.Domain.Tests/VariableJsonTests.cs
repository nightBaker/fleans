using System.Dynamic;

namespace Fleans.Domain.Tests;

[TestClass]
[DoNotParallelize] // changes the process time zone
public class VariableJsonTests
{
    [TestMethod]
    [DataRow("Asia/Almaty")]
    [DataRow("America/New_York")]
    [DataRow("UTC")]
    public void DateTimesAtTheEndsOfTheRange_AreReadAsWritten_InAnyServerTimeZone(string timeZone)
    {
        // Arrange
        using var _ = new ServerTimeZone(timeZone);
        (string Text, string Expected)[] cases =
        [
            ("9999-12-31T23:59:59+00:00", "9999-12-31T23:59:59Z"),
            ("9999-12-31T20:00:00+00:00", "9999-12-31T20:00:00Z"),
            ("9999-12-31T23:59:59Z", "9999-12-31T23:59:59Z"),
            ("0001-01-01T00:00:00+00:00", "0001-01-01T00:00:00Z"),
            ("0001-01-01T03:00:00+00:00", "0001-01-01T03:00:00Z"),
            ("0001-01-01T00:00:00Z", "0001-01-01T00:00:00Z"),
            ("2026-12-18T15:00:00+05:00", "2026-12-18T10:00:00Z"),
            ("2026-12-18T10:00:00", "2026-12-18T10:00:00"),
            // Outside the range of DateTime: its nearest end
            ("9999-12-31T23:59:59-05:00", "9999-12-31T23:59:59.9999999Z"),
            ("0001-01-01T00:00:00+05:00", "0001-01-01T00:00:00Z"),
        ];

        foreach (var (text, expected) in cases)
        {
            // Act
            var stored = Read($$"""{ "key": "{{text}}" }""")["key"];

            // Assert
            Assert.IsInstanceOfType<DateTime>(stored, text);
            Assert.AreEqual(expected, MessageCorrelationValue.TextOf(stored), $"variable {text}");
            Assert.AreEqual(expected, MessageCorrelationValue.TextOf(text), $"sender's {text}");
        }
    }

    [TestMethod]
    public void Deserialize_ReadsDateTimesInNestedObjectsAndLists()
    {
        // Arrange
        using var _ = new ServerTimeZone("Asia/Almaty");

        // Act
        var variables = Read("""{ "order": { "due": "9999-12-31T23:59:59+00:00" }, "dates": ["9999-12-31T23:59:59+00:00"] }""");

        // Assert
        var expected = new DateTime(9999, 12, 31, 23, 59, 59);
        Assert.AreEqual(expected, ((IDictionary<string, object?>)variables["order"]!)["due"]);
        Assert.AreEqual(expected, ((List<object>)variables["dates"]!)[0]);
    }

    [TestMethod]
    public void Deserialize_ReadsEverythingElse_LikeNewtonsoftsDefaults()
    {
        // Arrange
        using var _ = new ServerTimeZone("Asia/Almaty");
        const string json = """
            { "n": 1, "d": 1.5, "b": true, "z": null, "date": "2026-12-18", "text": "0123456789Text", "empty": "",
              "ms": "/Date(0)/", "utc": "2026-12-18T10:00:00.25Z", "none": "2026-12-18T10:00:00",
              "offset": "2026-12-18T15:00:00+03:00", "wideOffset": "2026-12-18T10:00:00+15:00", "msOffset": "/Date(0+1500)/",
              "2026-12-18T15:00:00+05:00": "name", "list": [1, "a", { "x": 2 }] }
            """;

        // Act
        var variables = VariableJson.Deserialize(json);

        // Assert
        var expected = Newtonsoft.Json.JsonConvert.DeserializeObject<ExpandoObject>(json);
        Assert.AreEqual(Newtonsoft.Json.JsonConvert.SerializeObject(expected), Newtonsoft.Json.JsonConvert.SerializeObject(variables));
        foreach (var (name, value) in expected!)
        {
            var read = ((IDictionary<string, object?>)variables)[name];
            Assert.AreEqual(value?.GetType(), read?.GetType(), name);
            Assert.AreEqual((value as DateTime?)?.Kind, (read as DateTime?)?.Kind, name);
        }
        Assert.IsEmpty(Read("null"));
        Assert.Throws<Newtonsoft.Json.JsonException>(() => VariableJson.Deserialize("{} x"));
    }

    private static IDictionary<string, object?> Read(string json) => VariableJson.Deserialize(json);
}
