using System.Security.Claims;

namespace Fleans.Api;

/// <summary>The rate-limit partition of a request: one budget per caller.</summary>
public static class RateLimitPartitionKey
{
    public static string For(HttpContext httpContext)
    {
        var user = httpContext.User;
        if (user.Identity?.IsAuthenticated == true)
        {
            // `sub` (mapped to NameIdentifier by JwtBearer's default inbound mapping) is stable
            // and unique per identity; client-credential tokens carry it too.
            var subject = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrEmpty(subject))
                return "sub:" + subject;
        }

        return "ip:" + (httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
    }
}
