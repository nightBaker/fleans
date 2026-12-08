using System.Net;
using System.Text;
using Fleans.ExternalTasks.Sdk;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Fleans.Application.Tests.ExternalTasks;

/// <summary>The SDK's client-credentials grant: the token request, its cache and the options that turn it on.</summary>
[TestClass]
public class ClientCredentialsTests
{
    private static readonly Uri TokenEndpoint = new("https://idp/realms/fleans/protocol/openid-connect/token");

    [TestMethod]
    public async Task First_call_requests_a_token_with_basic_authentication_and_later_calls_reuse_it()
    {
        // Arrange
        var endpoint = new FakeTokenEndpoint(TokenResponse("token-1", expiresIn: 300));
        var source = new ClientCredentialsTokenSource(Options(endpoint, scope: "fleans-worker"), new ManualTime());

        // Act
        var first = await source.GetTokenAsync(CancellationToken.None);
        var second = await source.GetTokenAsync(CancellationToken.None);

        // Assert
        Assert.AreEqual("token-1", first);
        Assert.AreEqual("token-1", second);
        Assert.HasCount(1, endpoint.Requests);
        var request = endpoint.Requests[0];
        Assert.AreEqual(TokenEndpoint, request.Uri);
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("plugins-host:s3cret%2B")), request.Authorization);
        Assert.AreEqual("grant_type=client_credentials&scope=fleans-worker", request.Body);
    }

    [TestMethod]
    [DataRow(300, 269, 271, DisplayName = "30 s before a long-lived token expires")]
    [DataRow(20, 9, 11, DisplayName = "at half the lifetime of a short-lived token")]
    public async Task Token_is_renewed_before_it_expires(int expiresIn, int stillCachedAt, int renewedAt)
    {
        // Arrange
        var endpoint = new FakeTokenEndpoint(TokenResponse("token-1", expiresIn), TokenResponse("token-2", expiresIn));
        var time = new ManualTime();
        var source = new ClientCredentialsTokenSource(Options(endpoint), time);
        await source.GetTokenAsync(CancellationToken.None);

        // Act
        time.Advance(TimeSpan.FromSeconds(stillCachedAt));
        var cached = await source.GetTokenAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(renewedAt - stillCachedAt));
        var renewed = await source.GetTokenAsync(CancellationToken.None);

        // Assert
        Assert.AreEqual("token-1", cached);
        Assert.AreEqual("token-2", renewed);
        Assert.HasCount(2, endpoint.Requests);
    }

    [TestMethod]
    public async Task Refused_grant_throws_with_the_status_and_the_next_call_asks_again()
    {
        // Arrange
        var endpoint = new FakeTokenEndpoint(
            (HttpStatusCode.Unauthorized, """{"error":"invalid_client"}"""),
            TokenResponse("token-1", expiresIn: 300));
        var source = new ClientCredentialsTokenSource(Options(endpoint), new ManualTime());

        // Act
        var refused = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => source.GetTokenAsync(CancellationToken.None).AsTask());
        var token = await source.GetTokenAsync(CancellationToken.None);

        // Assert
        Assert.AreEqual(HttpStatusCode.Unauthorized, refused.StatusCode);
        StringAssert.Contains(refused.Message, "invalid_client");
        Assert.AreEqual("token-1", token);
        Assert.HasCount(2, endpoint.Requests);
    }

    [TestMethod]
    [DataRow("""{"token_type":"Bearer"}""", DisplayName = "no access_token")]
    [DataRow("<html>Sign in</html>", DisplayName = "an HTML page")]
    [DataRow("""["token-1"]""", DisplayName = "a JSON array")]
    public async Task Response_without_an_access_token_throws_naming_the_endpoint(string body)
    {
        // Arrange
        var endpoint = new FakeTokenEndpoint((HttpStatusCode.OK, body));
        var source = new ClientCredentialsTokenSource(Options(endpoint), new ManualTime());

        // Act
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => source.GetTokenAsync(CancellationToken.None).AsTask());

        // Assert
        StringAssert.Contains(error.Message, TokenEndpoint.ToString());
    }

    [TestMethod]
    [DataRow("\"300\"", 269, 271, DisplayName = "expires_in as a string")]
    [DataRow("1e15", 86369, 86371, DisplayName = "expires_in beyond a day is capped")]
    [DataRow("null", 29, 31, DisplayName = "expires_in not a number: one minute")]
    public async Task Unusual_expires_in_values_still_give_a_lifetime(string expiresIn, int stillCachedAt, int renewedAt)
    {
        // Arrange
        var endpoint = new FakeTokenEndpoint(
            (HttpStatusCode.OK, $$"""{"access_token":"token-1","expires_in":{{expiresIn}}}"""),
            (HttpStatusCode.OK, $$"""{"access_token":"token-2","expires_in":{{expiresIn}}}"""));
        var time = new ManualTime();
        var source = new ClientCredentialsTokenSource(Options(endpoint), time);
        await source.GetTokenAsync(CancellationToken.None);

        // Act
        time.Advance(TimeSpan.FromSeconds(stillCachedAt));
        var cached = await source.GetTokenAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(renewedAt - stillCachedAt));
        var renewed = await source.GetTokenAsync(CancellationToken.None);

        // Assert
        Assert.AreEqual("token-1", cached);
        Assert.AreEqual("token-2", renewed);
    }

    [TestMethod]
    public async Task Configured_client_credentials_become_the_workers_token_provider()
    {
        // Arrange
        var endpoint = new FakeTokenEndpoint(TokenResponse("token-1", expiresIn: 300));
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Fleans:ExternalTaskWorker:EngineUrl"] = "http://engine",
            ["Fleans:ExternalTaskWorker:ClientCredentials:TokenEndpoint"] = TokenEndpoint.ToString(),
            ["Fleans:ExternalTaskWorker:ClientCredentials:ClientId"] = "plugins-host",
            ["Fleans:ExternalTaskWorker:ClientCredentials:ClientSecret"] = "s3cret",
        });
        builder.Services.AddFleansExternalTaskWorker(o => o.ClientCredentials!.HttpHandler = endpoint);
        using var host = builder.Build();

        // Act
        var provider = host.Services.GetRequiredService<IOptions<ExternalTaskWorkerOptions>>().Value.AccessTokenProvider;
        var token = provider is null ? null : await provider(CancellationToken.None);

        // Assert
        Assert.AreEqual("token-1", token);
    }

    [TestMethod]
    [DataRow(null, "plugins-host", "s3cret", null, DisplayName = "no token endpoint")]
    [DataRow("https://idp/token", null, "s3cret", null, DisplayName = "no client id")]
    [DataRow("https://idp/token", "plugins-host", " ", null, DisplayName = "a blank client secret")]
    [DataRow("https://idp/token", "plugins-host", "s3cret", "static-token", DisplayName = "an access token as well")]
    public void Incomplete_or_conflicting_client_credentials_fail_validation(
        string? tokenEndpoint, string? clientId, string? clientSecret, string? accessToken)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build()); // BindConfiguration reads it
        services.AddFleansExternalTaskWorker(o =>
        {
            o.EngineUrl = new Uri("http://engine");
            o.AccessToken = accessToken;
            o.ClientCredentials = new ClientCredentialsOptions
            {
                TokenEndpoint = tokenEndpoint is null ? null : new Uri(tokenEndpoint),
                ClientId = clientId,
                ClientSecret = clientSecret,
            };
        });
        using var provider = services.BuildServiceProvider();

        // Act + Assert
        Assert.ThrowsExactly<OptionsValidationException>(() => provider.GetRequiredService<IOptions<ExternalTaskWorkerOptions>>().Value);
    }

    private static ClientCredentialsOptions Options(HttpMessageHandler handler, string? scope = null) => new()
    {
        TokenEndpoint = TokenEndpoint,
        ClientId = "plugins-host",
        ClientSecret = "s3cret+",
        Scope = scope,
        HttpHandler = handler,
    };

    internal static (HttpStatusCode, string) TokenResponse(string token, int expiresIn) =>
        (HttpStatusCode.OK, $$"""{"access_token":"{{token}}","token_type":"Bearer","expires_in":{{expiresIn}}}""");

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}

/// <summary>A token endpoint answering with the given responses in turn (the last one repeats).</summary>
internal sealed class FakeTokenEndpoint(params (HttpStatusCode Status, string Body)[] responses) : HttpMessageHandler
{
    private int _next;

    public List<(Uri? Uri, string? Authorization, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add((request.RequestUri, request.Headers.Authorization?.ToString(), body));
            var (status, json) = responses[Math.Min(_next++, responses.Length - 1)];
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
