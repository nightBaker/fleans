namespace Fleans.Api.Authorization;

/// <summary>Startup warning for the default user-id claim of user tasks.</summary>
public static partial class UserIdClaimStartupLog
{
    [LoggerMessage(EventId = 8015, Level = LogLevel.Warning,
        Message = "Authentication:UserIdClaim is not set, so user tasks identify callers by 'preferred_username'. Some identity providers let users change that value; if yours does, a user can take another user's name. Set Authentication:UserIdClaim to an immutable claim (sub, oid) or make the username read-only in the identity provider.")]
    public static partial void LogUserIdClaimDefault(this ILogger logger);
}
