namespace Fleans.Domain;

/// <summary>
/// The canonical correlation value of a message subscription, as it appears in the correlation
/// grain key after the message name (#1238). A <c>correlationKey</c> naming one variable gives a
/// <see cref="Single"/> value: the variable's value, escaped. A comma-separated list of names
/// (<c>correlationKey="= businessId, signActionId"</c>) gives a <see cref="Composite"/> value: every
/// name with its value, sorted by name, so the sender's order does not matter.
/// </summary>
/// <remarks>
/// <see cref="Uri.EscapeDataString"/> escapes <c>=</c> and <c>&amp;</c>, so a single value never
/// contains them and can never equal a composite one: a sender that controls one correlation key
/// cannot address a subscription keyed by several values.
/// </remarks>
public static class MessageCorrelationValue
{
    /// <summary>
    /// The reserved name that stands for the instance's business id rather than a variable: a
    /// sender passes it as <c>BusinessId</c>, never in <c>CorrelationKeys</c>.
    /// </summary>
    public const string BusinessIdName = "businessId";

    /// <summary>
    /// A blank value gives an empty one, which no subscription key accepts, so a catch whose
    /// variable holds only whitespace fails its activity as before (#761) instead of subscribing
    /// on <c>%20</c>.
    /// </summary>
    public static string Single(string value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : Uri.EscapeDataString(value);

    /// <summary>Throws <see cref="ArgumentException"/> for no values, a blank name or value, or a repeated name.</summary>
    public static string Composite(IEnumerable<KeyValuePair<string, string>> values)
    {
        var pairs = values.ToList();
        if (pairs.Count == 0)
            throw new ArgumentException("A composite correlation key needs at least one value.", nameof(values));

        foreach (var (name, value) in pairs)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("A correlation key name must not be empty.", nameof(values));
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"The value of correlation key '{name}' must not be empty.", nameof(values));
        }

        var duplicate = pairs.GroupBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new ArgumentException($"Correlation key '{duplicate.Key}' is given more than once.", nameof(values));

        return string.Join('&', pairs
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
    }

    /// <summary>
    /// The variable names of a <c>correlationKey</c> expression: <c>"orderId"</c> or
    /// <c>"businessId, signActionId"</c>, with an optional leading <c>=</c>.
    /// </summary>
    public static IReadOnlyList<string> ParseNames(string expression)
        => expression.Trim().TrimStart('=')
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// The names and values of a <see cref="Composite"/> value, unescaped, in its (sorted) order;
    /// <c>null</c> for a <see cref="Single"/> value, which never contains <c>=</c>. For a sender
    /// that has only the subscription, such as the admin UI's Send (#1238).
    /// </summary>
    public static List<KeyValuePair<string, string>>? ParseComposite(string value)
    {
        if (!value.Contains('='))
            return null;

        return value.Split('&').Select(pair =>
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0)
                throw new ArgumentException($"'{value}' is not a composite correlation value.", nameof(value));
            return KeyValuePair.Create(
                Uri.UnescapeDataString(pair[..separator]), Uri.UnescapeDataString(pair[(separator + 1)..]));
        }).ToList();
    }
}
