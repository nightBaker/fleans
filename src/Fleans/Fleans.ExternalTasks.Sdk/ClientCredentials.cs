using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Fleans.ExternalTasks.Sdk;

/// <summary>
/// An OAuth 2.0 client-credentials grant (RFC 6749 §4.4) the SDK runs itself to get the engine's
/// bearer token — for a worker registered as a confidential client in Keycloak or another
/// identity provider. Bound from <c>…:ClientCredentials</c> of the worker's or subscriber's section.
/// </summary>
public sealed class ClientCredentialsOptions
{
    /// <summary>
    /// The token endpoint, e.g. <c>https://keycloak/realms/fleans/protocol/openid-connect/token</c>. Required.
    /// </summary>
    public Uri? TokenEndpoint { get; set; }

    /// <summary>The client id. Required.</summary>
    public string? ClientId { get; set; }

    /// <summary>The client secret, sent with HTTP basic authentication. Required.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Space-separated scopes to request; <c>null</c> for the client's default scopes.</summary>
    public string? Scope { get; set; }

    /// <summary>
    /// The HTTP handler for token requests. Leave <c>null</c> for a default
    /// <see cref="SocketsHttpHandler"/>; set it for tests or custom TLS / proxy settings.
    /// </summary>
    public HttpMessageHandler? HttpHandler { get; set; }

    internal bool IsComplete =>
        TokenEndpoint is { IsAbsoluteUri: true }
        && !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret);
}

/// <summary>
/// Gets a token from <see cref="ClientCredentialsOptions.TokenEndpoint"/> and reuses it until shortly
/// before it expires. A failed request throws: the call that needed the token fails and the worker
/// reconnects after its <c>ReconnectDelay</c>, asking again.
/// </summary>
internal sealed class ClientCredentialsTokenSource
{
    /// <summary>A token is renewed this long before it expires (or at half its lifetime, if shorter).</summary>
    internal static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(30);

    /// <summary>Lifetime assumed when the response has no <c>expires_in</c>.</summary>
    internal static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(1);

    /// <summary>Longest lifetime trusted from <c>expires_in</c>.</summary>
    internal static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(1);

    private readonly ClientCredentialsOptions _options;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private CachedToken? _cached;

    private sealed record CachedToken(string Value, DateTimeOffset RenewAt);

    public ClientCredentialsTokenSource(ClientCredentialsOptions options, TimeProvider time)
    {
        _options = options;
        _time = time;
        _http = options.HttpHandler is { } handler ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
    }

    /// <summary>
    /// The token provider for <paramref name="options"/>, or <c>null</c> when it has no token endpoint
    /// (options validation reports an incomplete grant).
    /// </summary>
    public static Func<CancellationToken, ValueTask<string?>>? ProviderFor(ClientCredentialsOptions? options) =>
        options?.TokenEndpoint is null ? null : new ClientCredentialsTokenSource(options, TimeProvider.System).GetTokenAsync;

    public async ValueTask<string?> GetTokenAsync(CancellationToken cancellationToken)
    {
        if (_cached is { } cached && _time.GetUtcNow() < cached.RenewAt)
            return cached.Value;

        await _refresh.WaitAsync(cancellationToken);
        try
        {
            // Another caller may have renewed it while this one waited.
            if (_cached is { } renewed && _time.GetUtcNow() < renewed.RenewAt)
                return renewed.Value;

            _cached = await RequestAsync(cancellationToken);
            return _cached.Value;
        }
        finally
        {
            _refresh.Release();
        }
    }

    private async Task<CachedToken> RequestAsync(CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
        if (!string.IsNullOrWhiteSpace(_options.Scope))
            form["scope"] = _options.Scope;

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form),
        };
        // RFC 6749 §2.3.1: id and secret are form-encoded before they are joined and base64-encoded.
        var credentials = $"{Uri.EscapeDataString(_options.ClientId!)}:{Uri.EscapeDataString(_options.ClientSecret!)}";
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));

        var requestedAt = _time.GetUtcNow();
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Token endpoint {_options.TokenEndpoint} refused the client-credentials grant for '{_options.ClientId}': " +
                $"{(int)response.StatusCode} {Truncate(body)}",
                inner: null, response.StatusCode);
        }

        using var json = TryParse(body);
        if (json is null
            || !json.RootElement.TryGetProperty("access_token", out var accessToken)
            || accessToken.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(accessToken.GetString()))
        {
            throw new InvalidOperationException(
                $"Token endpoint {_options.TokenEndpoint} answered without an access_token: {Truncate(body)}");
        }

        var lifetime = Lifetime(json.RootElement);
        var margin = lifetime / 2 < RefreshMargin ? lifetime / 2 : RefreshMargin;
        return new CachedToken(accessToken.GetString()!, requestedAt + lifetime - margin);
    }

    /// <summary>The body as a JSON object, or <c>null</c> (an HTML page from a proxy, for example).</summary>
    private static JsonDocument? TryParse(string body)
    {
        try
        {
            var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
                return json;
            json.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>expires_in</c>, as a number or (some providers) a string of one, capped at a day;
    /// <see cref="DefaultLifetime"/> when missing or not positive.
    /// </summary>
    private static TimeSpan Lifetime(JsonElement response)
    {
        if (!response.TryGetProperty("expires_in", out var expiresIn))
            return DefaultLifetime;
        var seconds = expiresIn.ValueKind switch
        {
            JsonValueKind.Number when expiresIn.TryGetDouble(out var n) => n,
            JsonValueKind.String when double.TryParse(expiresIn.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var n) => n,
            _ => 0,
        };
        return seconds > 0 ? TimeSpan.FromSeconds(Math.Min(seconds, MaxLifetime.TotalSeconds)) : DefaultLifetime;
    }

    private static string Truncate(string body) => body.Length <= 300 ? body : body[..300] + "…";
}
