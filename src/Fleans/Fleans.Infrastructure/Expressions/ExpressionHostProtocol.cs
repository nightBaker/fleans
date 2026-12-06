using System.Buffers.Binary;
using System.Dynamic;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace Fleans.Infrastructure.Expressions;

/// <summary>
/// The pipe protocol between a silo and its <c>Fleans.ExpressionHost</c> processes: one request,
/// then one response, each a 4-byte little-endian length and that many bytes of UTF-8 JSON.
/// <para>Request: <c>{"kind": "script" | "condition" | "mapping", "expression", "format", "variables"}</c>.
/// Response: <c>{"ok": true, "result"}</c> or <c>{"ok": false, "type", "message", "recycle"}</c>;
/// <c>recycle</c> asks the silo to replace the process (it ran out of memory).</para>
/// Variables travel as JSON, the form they are persisted in, so a value reads back as it would after
/// a reactivation: integers as <see cref="long"/>, objects as <see cref="ExpandoObject"/>.
/// </summary>
internal static class ExpressionHostProtocol
{
    public const string Script = "script";
    public const string Condition = "condition";
    public const string Mapping = "mapping";

    /// <summary>Larger frames are refused before they are read: 4 × the 1 MiB variables default leaves room.</summary>
    public const int MaxFrameBytes = 64 * 1024 * 1024;

    private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings
    {
        Converters = { new ExpandoObjectConverter() },
    });

    public static JObject Request(string kind, string expression, string? format, ExpandoObject variables) => new()
    {
        ["kind"] = kind,
        ["expression"] = expression,
        ["format"] = format,
        ["variables"] = JObject.FromObject(variables, Serializer),
    };

    public static ExpandoObject ToVariables(JToken? token) =>
        token is JObject obj ? obj.ToObject<ExpandoObject>(Serializer)! : new ExpandoObject();

    /// <summary>A JSON value as a variable value: <see cref="ExpandoObject"/>, <see cref="List{T}"/>, or a primitive.</summary>
    public static object? ToValue(JToken? token) => token switch
    {
        null => null,
        JObject obj => obj.ToObject<ExpandoObject>(Serializer),
        JArray array => array.Select(ToValue).ToList(),
        JValue value => value.Value,
        _ => token.ToString(),
    };

    public static JToken FromValue(object? value) =>
        value is null ? JValue.CreateNull() : JToken.FromObject(value, Serializer);

    public static async Task WriteAsync(Stream stream, JObject message, CancellationToken ct = default)
    {
        var body = Encoding.UTF8.GetBytes(message.ToString(Formatting.None));
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The next message, or <c>null</c> when the stream ended before one began.</summary>
    public static async Task<JObject?> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[4];
        if (!await ReadExactlyOrEndAsync(stream, header, ct).ConfigureAwait(false))
            return null;

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 0 or > MaxFrameBytes)
            throw new InvalidDataException($"Expression host frame of {length} bytes is outside 0..{MaxFrameBytes}.");

        var body = new byte[length];
        if (!await ReadExactlyOrEndAsync(stream, body, ct).ConfigureAwait(false))
            throw new EndOfStreamException("The expression host stream ended inside a message.");

        using var reader = new JsonTextReader(new StreamReader(new MemoryStream(body), Encoding.UTF8));
        return JObject.Load(reader);
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
                return read == 0 ? false : throw new EndOfStreamException("The expression host stream ended inside a message.");
            read += n;
        }
        return true;
    }
}
