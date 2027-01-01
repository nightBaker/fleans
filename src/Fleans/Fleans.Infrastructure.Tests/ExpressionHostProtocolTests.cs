using System.Buffers.Binary;
using System.Dynamic;
using System.Text;
using Fleans.Infrastructure.Expressions;

namespace Fleans.Infrastructure.Tests;

[TestClass]
public class ExpressionHostProtocolTests
{
    [TestMethod]
    public void Write_QueuedFrames_UseExactUtf8LengthsAndDoNotShareStorage()
    {
        var request = ExpressionHostProtocol.Request("condition", "имя", null, new ExpandoObject());
        var success = ExpressionHostProtocol.Success("да ✅");
        var failure = ExpressionHostProtocol.Failure(null, "ошибка", recycle: true);

        using var stream = new MemoryStream();
        ExpressionHostProtocol.Write(stream, request);
        ExpressionHostProtocol.Write(stream, success);
        ExpressionHostProtocol.Write(stream, failure);

        stream.Position = 0;
        AssertFrame(stream, """{"kind":"condition","expression":"имя","format":null,"variables":{}}""");
        AssertFrame(stream, """{"ok":true,"result":"да ✅"}""");
        AssertFrame(stream, """{"ok":false,"type":null,"message":"ошибка","recycle":true}""");
        Assert.AreEqual(stream.Length, stream.Position);
    }

    [TestMethod]
    public void Success_LargeResult_PreservesUnicodeAcrossBufferBoundaries()
    {
        // The high surrogate falls at the end of the first 512-character buffer.
        const string prefix = "{\"ok\":true,\"result\":\"";
        var result = new string('a', 511 - prefix.Length) + "😀" + new string('Ә', 65536);
        using var stream = new MemoryStream();
        ExpressionHostProtocol.Write(stream, ExpressionHostProtocol.Success(result));

        stream.Position = 0;
        AssertFrame(stream, prefix + result + "\"}");
        Assert.AreEqual(stream.Length, stream.Position);
    }

    [TestMethod]
    public void ReadResponse_DateTimeWithAnOffset_IsReadAsUtc()
    {
        // Arrange — a script that assigns a date-time string (#1273)
        var frame = ExpressionHostProtocol.Success("2026-12-18T15:00:00+05:00");

        // Act
        var response = ExpressionHostProtocol.ReadResponse(frame[4..], ExpressionHostProtocol.ReadValue);

        // Assert
        var value = Assert.IsInstanceOfType<DateTime>(response.Result);
        Assert.AreEqual(new DateTime(2026, 12, 18, 10, 0, 0), value);
        Assert.AreEqual(DateTimeKind.Utc, value.Kind);
    }

    private static void AssertFrame(Stream stream, string json)
    {
        Span<byte> header = stackalloc byte[4];
        stream.ReadExactly(header);
        var expected = Encoding.UTF8.GetBytes(json);
        Assert.AreEqual(expected.Length, BinaryPrimitives.ReadInt32LittleEndian(header));
        var body = new byte[expected.Length];
        stream.ReadExactly(body);
        CollectionAssert.AreEqual(expected, body);
    }
}
