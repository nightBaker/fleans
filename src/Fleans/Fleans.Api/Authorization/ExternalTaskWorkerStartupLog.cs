namespace Fleans.Api.Authorization;

/// <summary>Startup warning for the external-task worker endpoint (#1168).</summary>
public static partial class ExternalTaskWorkerStartupLog
{
    [LoggerMessage(EventId = 14547, Level = LogLevel.Warning,
        Message = "Authentication is off (Authentication:Authority is not set): any client that reaches this API can connect as an external-task worker, receive task variables and complete tasks. Use this only for local development.")]
    public static partial void LogWorkerEndpointUnauthenticated(this ILogger logger);
}
