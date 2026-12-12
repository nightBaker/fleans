using System.Net;
using System.Net.Sockets;
using Fleans.Api.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Fleans.Api.Tests;

[TestClass]
public class GrpcH2cEndpointTests
{
    private static IConfiguration Config(params (string Key, string Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.ToDictionary(e => e.Key, e => (string?)e.Value))
            .Build();

    [TestMethod]
    public void Unset_AddsNothing()
    {
        // Arrange
        var configuration = Config(("HTTP_PORTS", "8080"));

        // Act
        var settings = GrpcH2cEndpoint.BuildKestrelSettings(configuration);

        // Assert
        Assert.IsNull(settings);
    }

    [TestMethod]
    public void HttpPorts_AreCarriedOverNextToTheH2cEndpoint()
    {
        // Arrange
        var configuration = Config(("HTTP_PORTS", "8080"), (GrpcH2cEndpoint.PortKey, "8082"));

        // Act
        var settings = GrpcH2cEndpoint.BuildKestrelSettings(configuration)!;

        // Assert
        Assert.AreEqual("http://*:8080", settings["Kestrel:Endpoints:Http0:Url"]);
        Assert.AreEqual("http://*:8082", settings["Kestrel:Endpoints:Grpc:Url"]);
        Assert.AreEqual("Http2", settings["Kestrel:Endpoints:Grpc:Protocols"]);
        Assert.AreEqual("", settings["urls"]);
        Assert.AreEqual("", settings["http_ports"]);
        Assert.AreEqual("", settings["https_ports"]);
    }

    [TestMethod]
    public void Urls_WinOverHttpPorts()
    {
        // Arrange
        var configuration = Config(
            ("URLS", "http://+:8080;https://+:8443"), ("HTTP_PORTS", "9090"), (GrpcH2cEndpoint.PortKey, "8082"));

        // Act
        var settings = GrpcH2cEndpoint.BuildKestrelSettings(configuration)!;

        // Assert
        Assert.AreEqual("http://+:8080", settings["Kestrel:Endpoints:Http0:Url"]);
        Assert.AreEqual("https://+:8443", settings["Kestrel:Endpoints:Http1:Url"]);
        Assert.IsFalse(settings.ContainsKey("Kestrel:Endpoints:Http2:Url"));
    }

    [TestMethod]
    public void NoHostingAddress_KeepsKestrelDefault()
    {
        // Arrange
        var configuration = Config((GrpcH2cEndpoint.PortKey, "8082"));

        // Act
        var settings = GrpcH2cEndpoint.BuildKestrelSettings(configuration)!;

        // Assert
        Assert.AreEqual("http://localhost:5000", settings["Kestrel:Endpoints:Http0:Url"]);
    }

    [TestMethod]
    public void ExplicitKestrelEndpoints_AreLeftAlone()
    {
        // Arrange
        var configuration = Config(
            ("Kestrel:Endpoints:grpc:Url", "http://+:9000"), (GrpcH2cEndpoint.PortKey, "8082"));

        // Act
        var settings = GrpcH2cEndpoint.BuildKestrelSettings(configuration);

        // Assert
        Assert.IsNull(settings);
    }

    [TestMethod]
    [DataRow("HTTP_PORTS", "8082")]
    [DataRow("URLS", "http://+:8080;http://[::]:8082/")]
    public void H2cPortThatIsAlsoAnHttpPort_FailsFast(string key, string value)
    {
        // Arrange
        var configuration = Config((key, value), (GrpcH2cEndpoint.PortKey, "8082"));

        // Act
        var ex = Assert.ThrowsExactly<InvalidOperationException>(
            () => GrpcH2cEndpoint.BuildKestrelSettings(configuration));

        // Assert
        StringAssert.Contains(ex.Message, GrpcH2cEndpoint.PortKey);
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("65536")]
    [DataRow("grpc")]
    public void InvalidPort_FailsFast(string port)
    {
        // Arrange
        var configuration = Config((GrpcH2cEndpoint.PortKey, port));

        // Act
        var ex = Assert.ThrowsExactly<InvalidOperationException>(
            () => GrpcH2cEndpoint.BuildKestrelSettings(configuration));

        // Assert
        StringAssert.Contains(ex.Message, GrpcH2cEndpoint.PortKey);
    }

    [TestMethod]
    public async Task Kestrel_ServesHttp1OnTheHttpPortAndPriorKnowledgeHttp2OnTheH2cPort()
    {
        // Arrange
        var httpPort = FreePort();
        var h2cPort = FreePort();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            // --URLS on the command line wins over an ASPNETCORE_URLS the machine may set.
            Args = [$"--URLS=http://127.0.0.1:{httpPort}", $"--{GrpcH2cEndpoint.PortKey}={h2cPort}"],
        });
        builder.AddGrpcH2cEndpoint();
        await using var app = builder.Build();
        app.MapGet("/", (HttpContext ctx) => ctx.Request.Protocol);
        await app.StartAsync();
        using var client = new HttpClient();

        // Act
        var http1 = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{httpPort}/"));
        var h2c = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{h2cPort}/")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        });
        // Kestrel answers an HTTP/1.x request on an HTTP/2-only endpoint with 400.
        var http1OnH2c = await client.GetAsync($"http://127.0.0.1:{h2cPort}/");

        // Assert
        Assert.AreEqual("HTTP/1.1", await http1.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpVersion.Version20, h2c.Version);
        Assert.AreEqual("HTTP/2", await h2c.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.BadRequest, http1OnH2c.StatusCode);
        await app.StopAsync();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
