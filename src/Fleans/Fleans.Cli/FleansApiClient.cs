using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fleans.Cli;

/// <summary>
/// The calls <c>fleans plan</c> and <c>apply</c> make to a Fleans API:
/// <c>GET /Definitions/latest</c>, <c>POST /Definitions/deploy</c> and <c>POST /Deployments/requests</c>.
/// </summary>
internal sealed class FleansApiClient(HttpClient http, ApiAuth auth)
{
    /// <summary><c>GET /Definitions/latest</c> takes at most this many keys per request.</summary>
    public const int MaxKeysPerRequest = 100;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string? _bearer;

    /// <summary>The latest deployed version of each of <paramref name="keys"/> that the server has.</summary>
    public async Task<Dictionary<string, RemoteVersion>> GetLatestAsync(IReadOnlyList<string> keys, CancellationToken ct)
    {
        var latest = new Dictionary<string, RemoteVersion>(StringComparer.Ordinal);
        foreach (var batch in keys.Chunk(MaxKeysPerRequest))
        {
            var query = string.Join("&", batch.Select(k => "keys=" + Uri.EscapeDataString(k)));
            using var response = await SendAsync(HttpMethod.Get, "Definitions/latest?" + query, null, ct);
            await EnsureSuccessAsync(response, ct);
            foreach (var version in await response.Content.ReadFromJsonAsync<List<RemoteVersion>>(Json, ct) ?? [])
                latest[version.ProcessDefinitionKey] = version;
        }
        return latest;
    }

    /// <summary>
    /// <c>POST /Definitions/deploy</c>. Returns <c>null</c> when the server requires deploy approvals
    /// (409): the file then goes through <see cref="SubmitRequestAsync"/>.
    /// </summary>
    public async Task<DeployResult?> DeployAsync(string bpmnXml, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "Definitions/deploy",
            JsonContent.Create(new { bpmnXml }, options: Json), ct);
        if (response.StatusCode == HttpStatusCode.Conflict)
            return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<DeployResult>(Json, ct)
            ?? throw new FleansApiException(response.StatusCode, "empty response");
    }

    /// <summary>
    /// <c>POST /Deployments/requests</c>. <see cref="RequestResult.AlreadyOpen"/> is set when the
    /// server answered 200: an open request already held the same BPMN, and no new one was made.
    /// </summary>
    public async Task<RequestResult> SubmitRequestAsync(string bpmnXml, string? comment, bool deployDisabled,
        string? requestedBy, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "Deployments/requests",
            JsonContent.Create(new { bpmnXml, comment, deployDisabled, requestedBy }, options: Json), ct);
        await EnsureSuccessAsync(response, ct);
        var request = await response.Content.ReadFromJsonAsync<RequestResult>(Json, ct)
            ?? throw new FleansApiException(response.StatusCode, "empty response");
        return request with { AlreadyOpen = response.StatusCode == HttpStatusCode.OK };
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(method, path) { Content = content };
        var bearer = await GetBearerAsync(ct);
        if (bearer is not null)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await http.SendAsync(message, ct);
    }

    private async Task<string?> GetBearerAsync(CancellationToken ct)
    {
        if (_bearer is not null || auth.Token is not null)
            return _bearer ??= auth.Token;
        if (auth.TokenUrl is null)
            return null;

        // OAuth2 client credentials, once per run: a run is shorter than a token's lifetime.
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = auth.ClientId ?? "",
            ["client_secret"] = auth.ClientSecret ?? "",
        };
        if (!string.IsNullOrWhiteSpace(auth.Scope))
            form["scope"] = auth.Scope;
        using var response = await http.PostAsync(auth.TokenUrl, new FormUrlEncodedContent(form), ct);
        if (!response.IsSuccessStatusCode)
            throw new FleansApiException(response.StatusCode, "the token endpoint refused the client credentials");
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(ct);
        if (string.IsNullOrEmpty(token?.AccessToken))
            throw new FleansApiException(response.StatusCode, "the token endpoint returned no access_token");
        return _bearer = token.AccessToken;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;
        // Redirects are not followed: a POST would come back as a GET without the token.
        if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            throw new FleansApiException(response.StatusCode,
                $"the server redirects to {location}; use that address as --server");
        var body = await response.Content.ReadAsStringAsync(ct);
        var detail = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase ?? "no details" : body;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var name in new[] { "error", "detail", "title" })
                    if (json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        detail = value.GetString()!;
                        break;
                    }
        }
        catch (JsonException)
        {
        }
        throw new FleansApiException(response.StatusCode, detail);
    }

    private sealed record TokenResponse([property: JsonPropertyName("access_token")] string? AccessToken);
}

/// <summary>How the CLI authenticates: a bearer token, or OAuth2 client credentials, or nothing.</summary>
internal sealed record ApiAuth(string? Token, string? TokenUrl, string? ClientId, string? ClientSecret, string? Scope)
{
    public bool IsConfigured => Token is not null || TokenUrl is not null;
}

/// <summary>A row of <c>GET /Definitions/latest</c>.</summary>
internal sealed record RemoteVersion(string ProcessDefinitionKey, int Version, bool IsActive, string BpmnSha256);

/// <summary>The answer of <c>POST /Definitions/deploy</c>. <c>Unchanged</c> comes from servers that deploy idempotently.</summary>
internal sealed record DeployResult(string ProcessDefinitionKey, int Version, List<string>? Warnings, bool Unchanged);

/// <summary>The fields of a deployment request the CLI reports.</summary>
internal sealed record RequestResult(Guid Id, string ProcessDefinitionKey, string Status, int RequiredApprovals,
    List<object>? Approvals, int? DeployedVersion, string? DeployError, List<string>? Warnings)
{
    [JsonIgnore] public bool AlreadyOpen { get; init; }
}

internal sealed class FleansApiException(HttpStatusCode status, string detail)
    : Exception($"HTTP {(int)status}: {detail}");
