using Microsoft.Extensions.Logging;

namespace Fleans.ServiceDefaults.Authorization;

/// <summary>Startup warning of a host that runs without authentication (#1176).</summary>
public static partial class AnonymousStartupLog
{
    [LoggerMessage(EventId = 14800, Level = LogLevel.Warning,
        Message = "{Host} runs WITHOUT authentication (Development, or Authentication:AllowAnonymous=true): anyone who reaches it can deploy and run processes and read their data. Do not expose it to untrusted networks.")]
    public static partial void LogRunningWithoutAuthentication(this ILogger logger, string host);
}
