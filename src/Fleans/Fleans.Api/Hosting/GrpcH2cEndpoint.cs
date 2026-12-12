namespace Fleans.Api.Hosting;

/// <summary>
/// Optional cleartext HTTP/2 (h2c) endpoint for native gRPC clients (#1215).
/// </summary>
/// <remarks>
/// Without TLS there is no ALPN, so a plain <c>http://</c> endpoint serves HTTP/1.1 only: gRPC-Web
/// works there (the .NET SDK's default), native gRPC (grpc-go, grpcio, grpc-java) does not. Setting
/// <see cref="PortKey"/> adds an <c>Http2</c>-only endpoint on that port. Kestrel endpoints from
/// configuration replace <c>URLS</c> / <c>HTTP_PORTS</c> / <c>HTTPS_PORTS</c>, so those addresses
/// are carried over as configuration endpoints too, and changing the HTTP port keeps working. A host
/// that configures <c>Kestrel:Endpoints</c> itself owns its endpoints: the setting is ignored there.
/// </remarks>
public static class GrpcH2cEndpoint
{
    public const string PortKey = "Fleans:Grpc:H2cPort";

    /// <summary>Adds the h2c endpoint when <see cref="PortKey"/> is set.</summary>
    public static WebApplicationBuilder AddGrpcH2cEndpoint(this WebApplicationBuilder builder)
    {
        var settings = BuildKestrelSettings(builder.Configuration);
        if (settings is not null)
            builder.Configuration.AddInMemoryCollection(settings);
        return builder;
    }

    /// <summary>
    /// The configuration entries that add the h2c endpoint, or <c>null</c> when there is nothing to
    /// add (setting unset, or <c>Kestrel:Endpoints</c> configured explicitly).
    /// </summary>
    public static Dictionary<string, string?>? BuildKestrelSettings(IConfiguration configuration)
    {
        var rawPort = configuration[PortKey];
        if (string.IsNullOrWhiteSpace(rawPort))
            return null;
        if (!int.TryParse(rawPort, out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException(
                $"{PortKey} must be a TCP port between 1 and 65535, got '{rawPort}'.");
        if (configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
            return null;

        var urls = HostingUrls(configuration);
        if (urls.Any(u => UsesPort(u, port)))
            throw new InvalidOperationException(
                $"{PortKey} ({port}) is also an HTTP port (URLS / HTTP_PORTS / HTTPS_PORTS: {string.Join(";", urls)}). " +
                $"Pick another port for one of them, or set {PortKey} empty to turn the h2c endpoint off.");

        var settings = new Dictionary<string, string?>
        {
            // The hosting addresses move into Kestrel:Endpoints below; left set, Kestrel would log
            // "Overriding address(es)" on every start.
            [WebHostDefaults.ServerUrlsKey] = "",
            [WebHostDefaults.HttpPortsKey] = "",
            [WebHostDefaults.HttpsPortsKey] = "",
            ["Kestrel:Endpoints:Grpc:Url"] = $"http://*:{port}",
            ["Kestrel:Endpoints:Grpc:Protocols"] = "Http2",
        };
        for (var i = 0; i < urls.Count; i++)
            settings[$"Kestrel:Endpoints:Http{i}:Url"] = urls[i];
        return settings;
    }

    // Mirrors the web host: URLS wins; otherwise HTTP_PORTS / HTTPS_PORTS; otherwise Kestrel's
    // http://localhost:5000 default.
    private static List<string> HostingUrls(IConfiguration configuration)
    {
        var urls = Split(configuration[WebHostDefaults.ServerUrlsKey]);
        if (urls.Count > 0)
            return urls;
        urls.AddRange(Split(configuration[WebHostDefaults.HttpPortsKey]).Select(p => $"http://*:{p}"));
        urls.AddRange(Split(configuration[WebHostDefaults.HttpsPortsKey]).Select(p => $"https://*:{p}"));
        if (urls.Count == 0)
            urls.Add("http://localhost:5000");
        return urls;
    }

    // Kestrel URLs may use * / + hosts, which Uri doesn't parse; only the port matters here.
    private static bool UsesPort(string url, int port)
    {
        var authority = url.Split("://", 2) is [_, var rest] ? rest.Split('/')[0] : url;
        var colon = authority.LastIndexOf(':');
        return colon >= 0 && colon > authority.LastIndexOf(']')
            && int.TryParse(authority[(colon + 1)..], out var p) && p == port;
    }

    private static List<string> Split(string? value) =>
        (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
