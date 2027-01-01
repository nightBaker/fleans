using System.Buffers.Binary;
using System.Dynamic;
using System.Text;
using Fleans.Domain;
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

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    // Messages are written and read as a stream of tokens, without a JObject in between: building one
    // cost more than the evaluation itself (#1181 load test).

    public static byte[] Request(string kind, string expression, string? format, ExpandoObject variables) =>
        Frame(writer =>
        {
            writer.WritePropertyName("kind");
            writer.WriteValue(kind);
            writer.WritePropertyName("expression");
            writer.WriteValue(expression);
            writer.WritePropertyName("format");
            writer.WriteValue(format);
            writer.WritePropertyName("variables");
            Serializer.Serialize(writer, variables);
        });

    public static byte[] Success(object? result) => Frame(writer =>
    {
        writer.WritePropertyName("ok");
        writer.WriteValue(true);
        writer.WritePropertyName("result");
        Serializer.Serialize(writer, result);
    });

    public static byte[] Failure(string? type, string message, bool recycle) => Frame(writer =>
    {
        writer.WritePropertyName("ok");
        writer.WriteValue(false);
        writer.WritePropertyName("type");
        writer.WriteValue(type);
        writer.WritePropertyName("message");
        writer.WriteValue(message);
        writer.WritePropertyName("recycle");
        writer.WriteValue(recycle);
    });

    /// <summary>A request as the host reads it.</summary>
    public sealed record HostRequest(string? Kind, string Expression, string? Format, ExpandoObject Variables);

    public static HostRequest ReadRequest(byte[] body)
    {
        string? kind = null, expression = null, format = null;
        ExpandoObject? variables = null;
        using var reader = Reader(body);
        while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
        {
            var name = (string)reader.Value!;
            reader.Read();
            switch (name)
            {
                case "kind": kind = reader.Value as string; break;
                case "expression": expression = reader.Value as string; break;
                case "format": format = reader.Value as string; break;
                case "variables": variables = Serializer.Deserialize<ExpandoObject>(reader); break;
                default: reader.Skip(); break;
            }
        }
        return new HostRequest(kind, expression ?? "", format, variables ?? new ExpandoObject());
    }

    /// <summary>A response as the silo reads it: <paramref name="readResult"/> reads <c>result</c> in place.</summary>
    public sealed record HostResponse<T>(bool Ok, T? Result, string? Type, string? Message, bool Recycle);

    public static HostResponse<T> ReadResponse<T>(byte[] body, Func<JsonReader, T> readResult)
    {
        bool ok = false, recycle = false;
        T? result = default;
        string? type = null, message = null;
        using var reader = Reader(body);
        while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
        {
            var name = (string)reader.Value!;
            reader.Read();
            switch (name)
            {
                case "ok": ok = reader.Value is true; break;
                case "result": result = readResult(reader); break;
                case "type": type = reader.Value as string; break;
                case "message": message = reader.Value as string; break;
                case "recycle": recycle = reader.Value is true; break;
                default: reader.Skip(); break;
            }
        }
        return new HostResponse<T>(ok, result, type, message, recycle);
    }

    /// <summary>The current value as script variables: an object, or empty for null.</summary>
    public static ExpandoObject ReadVariables(JsonReader reader) =>
        Serializer.Deserialize<ExpandoObject>(reader) ?? new ExpandoObject();

    /// <summary>The current value as a variable value: <see cref="ExpandoObject"/>, <see cref="List{T}"/>, or a primitive.</summary>
    public static object? ReadValue(JsonReader reader) => ToValue(JToken.ReadFrom(reader));

    private static object? ToValue(JToken token) => token switch
    {
        JObject obj => obj.ToObject<ExpandoObject>(Serializer),
        JArray array => array.Select(ToValue).ToList(),
        JValue value => value.Value,
        _ => token.ToString(),
    };

    private static byte[] Frame(Action<JsonWriter> writeProperties)
    {
        using var buffer = new MemoryStream();
        buffer.Write(stackalloc byte[4]);
        using (var text = new StreamWriter(buffer, Utf8, bufferSize: 512, leaveOpen: true))
        using (var writer = new JsonTextWriter(text) { Formatting = Formatting.None })
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }
        var frame = buffer.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(frame, frame.Length - 4);
        return frame;
    }

    private static JsonTextReader Reader(byte[] body)
    {
        var reader = VariableJson.CreateReader(new StreamReader(new MemoryStream(body), Utf8));
        reader.Read(); // StartObject
        return reader;
    }

    public static void Write(Stream stream, byte[] frame)
    {
        stream.Write(frame);
        stream.Flush();
    }

    /// <summary>The body of the next message, or <c>null</c> when the stream ended before one began.</summary>
    public static byte[]? Read(Stream stream)
    {
        var header = new byte[4];
        if (!ReadExactlyOrEnd(stream, header))
            return null;

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 0 or > MaxFrameBytes)
            throw new InvalidDataException($"Expression host frame of {length} bytes is outside 0..{MaxFrameBytes}.");

        var body = new byte[length];
        if (!ReadExactlyOrEnd(stream, body))
            throw new EndOfStreamException("The expression host stream ended inside a message.");
        return body;
    }

    private static bool ReadExactlyOrEnd(Stream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n == 0)
                return read == 0 ? false : throw new EndOfStreamException("The expression host stream ended inside a message.");
            read += n;
        }
        return true;
    }
}
