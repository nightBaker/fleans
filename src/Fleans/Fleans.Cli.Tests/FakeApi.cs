using System.Net;
using System.Text;
using System.Text.Json;

namespace Fleans.Cli.Tests;

/// <summary>
/// A stand-in Fleans API: answers GET /Definitions/latest from <see cref="Latest"/>, and
/// POST /Definitions/deploy and /Deployments/requests as configured, recording every request.
/// </summary>
internal sealed class FakeApi : HttpMessageHandler
{
    public Dictionary<string, (int Version, string Sha)> Latest { get; } = new();
    public string? FailedDeployKey { get; set; }
    public bool ApprovalsRequired { get; set; }
    public bool RequestAlreadyOpen { get; set; }
    /// <summary>Answers every call with this HTML page, as the Web UI or a proxy would.</summary>
    public bool ServesHtml { get; set; }
    /// <summary>Deploys answer a 409 that is not about approvals.</summary>
    public bool DeployConflicts { get; set; }
    /// <summary>How many API calls to answer 429 (with Retry-After: 3) before answering for real.</summary>
    public int Throttled { get; set; }
    public List<(HttpMethod Method, string PathAndQuery, string? Body, string? Authorization)> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.PathAndQuery;
        Requests.Add((request.Method, path, body, request.Headers.Authorization?.ToString()));

        if (ServesHtml)
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<!DOCTYPE html><html></html>", Encoding.UTF8, "text/html"),
            };

        if (Throttled > 0 && path.StartsWith("/api/", StringComparison.Ordinal))
        {
            Throttled--;
            var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            throttled.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return throttled;
        }

        if (path == "/token")
            return Json(HttpStatusCode.OK, new { access_token = "issued-token", expires_in = 300 });

        if (request.Method == HttpMethod.Get && path.StartsWith("/api/Definitions/latest?", StringComparison.Ordinal))
        {
            var keys = path["/api/Definitions/latest?".Length..].Split('&')
                .Select(p => Uri.UnescapeDataString(p["keys=".Length..]));
            return Json(HttpStatusCode.OK, keys.Where(Latest.ContainsKey).Select(k => new
            {
                processDefinitionKey = k, version = Latest[k].Version, isActive = true,
                deployedAt = DateTimeOffset.UnixEpoch, bpmnSha256 = Latest[k].Sha,
            }));
        }

        var key = body is null ? null : ProcessKeyOf(body);
        if (path == "/api/Definitions/deploy")
            return ApprovalsRequired
                ? Json(HttpStatusCode.Conflict, new { error = "approvals required", code = "approvals-required" })
                : DeployConflicts
                ? Json(HttpStatusCode.Conflict, new { error = "The request conflicts with the current state." })
                : Json(HttpStatusCode.OK, new { processDefinitionKey = key, version = NextVersion(key!), warnings = Array.Empty<string>() });

        if (path == "/api/Deployments/requests" && key == FailedDeployKey)
            return Json(HttpStatusCode.Created, new
            {
                id = Guid.NewGuid(), processDefinitionKey = key, status = "Approved",
                deployError = "Invalid expression",
            });

        if (path == "/api/Deployments/requests")
            return Json(RequestAlreadyOpen ? HttpStatusCode.OK : HttpStatusCode.Created, new
            {
                id = Guid.Parse("11111111-2222-3333-4444-555555555555"), processDefinitionKey = key, requestedBy = "ci",
                status = "Pending", requiredApprovals = 2, approvals = Array.Empty<object>(), deployDisabled = false,
                reviewerGroups = Array.Empty<string>(),
            });

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private int NextVersion(string key) => Latest.TryGetValue(key, out var v) ? v.Version + 1 : 1;

    private static string ProcessKeyOf(string body)
    {
        using var json = JsonDocument.Parse(body);
        var xml = json.RootElement.GetProperty("bpmnXml").GetString()!;
        var start = xml.IndexOf("<process id=\"", StringComparison.Ordinal) + "<process id=\"".Length;
        return xml[start..xml.IndexOf('"', start)];
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object value) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json"),
    };
}
