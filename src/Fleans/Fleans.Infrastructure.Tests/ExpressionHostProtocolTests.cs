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
    [DoNotParallelize] // changes the process time zone
    public void ReadResponse_DateTimes_KeepTheirInstant_AndLocalTimeStaysLocal()
    {
        // Arrange — what a script assigns: a sentinel string (#1273), a DateTime.Now
        using var _ = new Fleans.Domain.Tests.ServerTimeZone("Asia/Almaty");
        var now = DateTime.Now;
        var sentinelFrame = ExpressionHostProtocol.Success("9999-12-31T23:59:59+00:00");
        var nowFrame = ExpressionHostProtocol.Success(now);

        // Act
        var sentinel = ExpressionHostProtocol.ReadResponse(sentinelFrame[4..], ExpressionHostProtocol.ReadValue).Result;
        var local = ExpressionHostProtocol.ReadResponse(nowFrame[4..], ExpressionHostProtocol.ReadValue).Result;

        // Assert
        Assert.AreEqual(new DateTime(9999, 12, 31, 23, 59, 59), sentinel);
        Assert.AreEqual(now, local);
        Assert.AreEqual(DateTimeKind.Local, ((DateTime)local!).Kind);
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
