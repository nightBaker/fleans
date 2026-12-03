using System.Net.Http.Headers;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;

namespace Fleans.ExternalTasks.Sdk;

/// <summary>The gRPC channel to a Fleans API, shared by the worker and the lifecycle-event subscriber.</summary>
internal static class EngineChannel
{
    public static GrpcChannel Create(
        Uri engineUrl, bool useGrpcWeb, HttpMessageHandler? httpHandler,
        string? accessToken, Func<CancellationToken, ValueTask<string?>>? accessTokenProvider)
    {
        HttpMessageHandler handler = httpHandler ?? new SocketsHttpHandler
        {
            // Long-lived stream: keep the HTTP/2 connection alive through idle NATs and proxies.
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            EnableMultipleHttp2Connections = true,
        };
        if (accessTokenProvider is not null || accessToken is not null)
            handler = new BearerTokenHandler(accessToken, accessTokenProvider) { InnerHandler = handler };
        if (useGrpcWeb)
            handler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, handler) { HttpVersion = System.Net.HttpVersion.Version11 };

        return GrpcChannel.ForAddress(engineUrl, new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = httpHandler is null,
            // Inputs, variables and results are JSON documents; let them be as large as the
            // engine allows (Fleans:Variables:MaxSizeBytes).
            MaxReceiveMessageSize = null,
            MaxSendMessageSize = null,
        });
    }

    /// <summary>Adds <c>Authorization: Bearer …</c> — over plain HTTP too, unlike gRPC call credentials.</summary>
    private sealed class BearerTokenHandler(
        string? accessToken, Func<CancellationToken, ValueTask<string?>>? accessTokenProvider) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = accessTokenProvider is not null
                ? await accessTokenProvider(cancellationToken)
                : accessToken;
            if (!string.IsNullOrEmpty(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
