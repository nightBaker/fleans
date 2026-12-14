using Fleans.Domain;

namespace Fleans.Application.Grains;

public static class MessageCorrelationKey
{
    /// <summary>
    /// Longest composite key the correlation tables store (the <c>MessageCorrelations.Key</c>
    /// column). Enforced here so SQLite, which ignores column lengths, rejects the same keys
    /// Postgres would.
    /// </summary>
    public const int MaxLength = 1024;

    /// <summary>The key of a subscription correlated by one raw value.</summary>
    public static string Build(string messageName, string correlationKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationKey);
        return BuildForValue(messageName, MessageCorrelationValue.Single(correlationKey));
    }

    /// <summary>
    /// Like <see cref="Build"/>, but returns <c>null</c> when the composite is over
    /// <see cref="MaxLength"/> — no subscription can exist under such a key.
    /// </summary>
    public static string? TryBuild(string messageName, string correlationKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationKey);
        return TryBuildForValue(messageName, MessageCorrelationValue.Single(correlationKey));
    }

    /// <summary>
    /// The key of a subscription correlated by a canonical value (<see cref="MessageCorrelationValue"/>:
    /// single or composite, already escaped), as <c>SubscribeMessageEffect</c> carries it (#1238).
    /// </summary>
    public static string BuildForValue(string messageName, string correlationValue)
        => TryBuildForValue(messageName, correlationValue) ?? throw new ArgumentException(
            $"The message name plus the escaped correlation key is longer than {MaxLength} characters.");

    /// <summary>Like <see cref="BuildForValue"/>, but <c>null</c> when the key is over <see cref="MaxLength"/>.</summary>
    public static string? TryBuildForValue(string messageName, string correlationValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageName);
        ArgumentException.ThrowIfNullOrWhiteSpace(correlationValue);
        var key = $"{messageName}/{correlationValue}";
        return key.Length <= MaxLength ? key : null;
    }

    /// <summary>
    /// The message-name part of a key produced by <see cref="Build"/>, for display. Returns the
    /// input unchanged when it has no separator, so one malformed row cannot break a listing.
    /// </summary>
    public static string MessageNameOf(string key)
    {
        var separator = key.LastIndexOf('/');
        return separator < 0 ? key : key[..separator];
    }

    /// <summary>
    /// The canonical correlation value part of a key produced by <see cref="BuildForValue"/>, still
    /// escaped (<see cref="MessageCorrelationValue"/>); empty when the key has no separator.
    /// </summary>
    public static string ValueOf(string key)
    {
        var separator = key.LastIndexOf('/');
        return separator < 0 ? string.Empty : key[(separator + 1)..];
    }

    /// <summary>
    /// Splits a key produced by <see cref="Build"/> or <see cref="BuildForValue"/>. The escaped
    /// correlation value never contains '/', so the last '/' separates it from the message name. A
    /// composite value comes back unescaped as <c>name=value&amp;…</c>, for display.
    /// </summary>
    public static (string MessageName, string CorrelationKey) Parse(string key)
    {
        var separator = key.LastIndexOf('/');
        if (separator < 0)
            throw new ArgumentException($"'{key}' is not a message correlation key.", nameof(key));
        return (key[..separator], Uri.UnescapeDataString(key[(separator + 1)..]));
    }
}
