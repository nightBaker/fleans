using System.Dynamic;
using Newtonsoft.Json;

namespace Fleans.Domain;

/// <summary>
/// Reads workflow variables from JSON wherever a value enters the engine: REST, the admin UI, a
/// worker's result and the expression host. Same rules as Newtonsoft's defaults (an ISO 8601
/// date-time string becomes a <see cref="DateTime"/>, #1038), except for a date-time with an offset
/// near <see cref="DateTime.MinValue"/> / <see cref="DateTime.MaxValue"/>: Newtonsoft reads it as
/// local time and clamps there, which moved it by up to the server's UTC offset (#1273). Such a
/// value is read as UTC instead.
/// </summary>
public static class VariableJson
{
    /// <summary>The JSON object as variables; empty for JSON <c>null</c>.</summary>
    public static ExpandoObject Deserialize(string json)
    {
        using var reader = CreateReader(new StringReader(json));
        // As JsonConvert does: text after the object is an error.
        var serializer = JsonSerializer.CreateDefault();
        serializer.CheckAdditionalContent = true;
        return serializer.Deserialize<ExpandoObject>(reader) ?? new ExpandoObject();
    }

    public static JsonTextReader CreateReader(TextReader text) => new VariableReader(text);

    /// <summary>
    /// The date-time a string reads as, or <c>null</c> when it stays text. An instant that
    /// does not fit the server's local time is given in UTC, and one outside the range of
    /// <see cref="DateTime"/> as the nearest end of the range.
    /// </summary>
    public static DateTime? ReadDateTime(string text)
    {
        // The only two shapes Newtonsoft recognizes; spares every other string a second reader.
        if (text is not [_, _, _, _, _, _, _, _, _, _, 'T', ..] && !text.StartsWith("/Date(", StringComparison.Ordinal))
            return null;

        if (Read(text, DateParseHandling.DateTime) is not DateTime dateTime)
            return null;
        if (dateTime.Kind != DateTimeKind.Local)
            return dateTime;

        object? instant;
        try
        {
            instant = Read(text, DateParseHandling.DateTimeOffset);
        }
        catch (ArgumentOutOfRangeException)
        {
            return dateTime; // an offset beyond ±14 hours, which only DateTimeOffset refuses
        }

        var utc = instant is DateTimeOffset value
            ? value.UtcDateTime
            : DateTime.SpecifyKind(dateTime.Year == 1 ? DateTime.MinValue : DateTime.MaxValue, DateTimeKind.Utc);
        return dateTime.ToUniversalTime() == utc ? dateTime : utc;
    }

    private static object? Read(string text, DateParseHandling handling)
    {
        using var reader = new JsonTextReader(new StringReader(JsonConvert.ToString(text))) { DateParseHandling = handling };
        reader.Read();
        return reader.Value;
    }

    private sealed class VariableReader : JsonTextReader
    {
        public VariableReader(TextReader text) : base(text) => DateParseHandling = DateParseHandling.None;

        public override bool Read()
        {
            if (!base.Read())
                return false;
            if (TokenType == JsonToken.String && ReadDateTime((string)Value!) is { } dateTime)
                SetToken(JsonToken.Date, dateTime, updateIndex: false);
            return true;
        }
    }
}
