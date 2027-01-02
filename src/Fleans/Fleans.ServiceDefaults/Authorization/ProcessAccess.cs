using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Fleans.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Fleans.ServiceDefaults.Authorization;

/// <summary>
/// Computes which processes a caller may touch in one operation (#1269): all of them with a global
/// role (<c>Authentication:RoleClaim</c>), else those named by the process roles that satisfy the
/// operation's policy. A process role is a <c>role:key</c> value of the
/// <c>Authentication:ProcessRoles:Claim</c> claim — one claim per value (a JSON array) or
/// space-separated values in one claim — where the key is exact, a prefix ending in <c>*</c>, or
/// <c>*</c>. The claim is read only with <c>Authentication:ProcessRoles:Enabled</c>. It only adds
/// access: a missing, misspelled or malformed value grants nothing.
/// </summary>
public sealed partial class ProcessAccess
{
    public const string EnabledKey = "Authentication:ProcessRoles:Enabled";
    public const string ClaimKey = "Authentication:ProcessRoles:Claim";
    public const string DefaultClaim = "fleans_process_roles";

    // Bounds the memory of values already reported; the identity provider issues few distinct ones.
    private const int MaxReportedGrants = 1000;

    // `user` is limited by task assignment and `worker` by task types, so neither is granted per process.
    private static readonly string[] ProcessRoles =
    [
        FleansRoles.Admin, FleansRoles.Operator, FleansRoles.Viewer,
        FleansRoles.Starter, FleansRoles.Deployer, FleansRoles.Debugger,
    ];

    private readonly bool _authEnabled;
    private readonly bool _enabled;
    private readonly string _roleClaim;
    private readonly string _claim;
    private readonly ILogger<ProcessAccess> _logger;
    private readonly ConcurrentDictionary<string, bool> _reportedGrants = new(StringComparer.Ordinal);

    public ProcessAccess(IConfiguration configuration, bool authEnabled, ILogger<ProcessAccess> logger)
    {
        _authEnabled = authEnabled;
        _enabled = configuration.GetValue(EnabledKey, false);
        _roleClaim = FleansAuthorizationExtensions.ResolveRoleClaim(configuration);
        var claim = configuration[ClaimKey];
        _claim = string.IsNullOrWhiteSpace(claim) ? DefaultClaim : claim;
        _logger = logger;
    }

    /// <summary>
    /// The processes <paramref name="user"/> may touch in an operation that requires
    /// <paramref name="policy"/>, one of the global <see cref="FleansPolicies"/> names. A policy
    /// without a process variant (<see cref="FleansPolicies.RequireWorker"/>) is satisfied by a
    /// global role only.
    /// </summary>
    public ProcessScope ScopeOf(ClaimsPrincipal user, string policy)
    {
        var roles = FleansAuthorizationExtensions.RolesOf(policy);
        if (!_authEnabled || FleansAuthorizationExtensions.HasAnyRole(user, _roleClaim, roles))
            return ProcessScope.All;
        if (!_enabled || !FleansAuthorizationExtensions.HasProcessVariant(policy))
            return ProcessScope.None;

        var keys = new List<string>();
        var prefixes = new List<string>();
        foreach (var value in user.FindAll(_claim)
                     .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (!TryParseGrant(value, out var role, out var key))
            {
                ReportInvalidGrant(value);
                continue;
            }
            if (!roles.Contains(role, StringComparer.Ordinal))
                continue;
            if (key == "*")
                return ProcessScope.All;
            if (key.EndsWith('*'))
                prefixes.Add(key[..^1]);
            else
                keys.Add(key);
        }
        return new ProcessScope(false, keys, prefixes);
    }

    /// <summary>Logs at startup whether this host reads process roles.</summary>
    public void LogStartup() => LogProcessRoles(_enabled, _claim);

    /// <summary>
    /// Logs a <c>403</c>: the caller named a process outside their scope. The response does not say
    /// whether the process exists.
    /// </summary>
    public void LogRefused(ClaimsPrincipal user, string operation, string processDefinitionKey) =>
        LogProcessRefused(operation, processDefinitionKey, FleansAuthorizationExtensions.ClientOf(user));

    /// <summary>
    /// Logs a <c>404</c> given to a caller limited to some processes: the id is unknown or belongs to
    /// another process. The caller cannot tell which, and neither does the log.
    /// </summary>
    public void LogNotFound(ClaimsPrincipal user, string operation, Guid id) =>
        LogIdNotInScope(operation, id, FleansAuthorizationExtensions.ClientOf(user));

    private static bool TryParseGrant(
        string value, [NotNullWhen(true)] out string? role, [NotNullWhen(true)] out string? key)
    {
        role = key = null;
        var separator = value.IndexOf(':');
        if (separator < 0)
            return false;

        var grantedRole = value[..separator];
        var grantedKey = value[(separator + 1)..];
        // `*` only ends a prefix: anywhere else the value was meant as a pattern we do not support.
        var wildcard = grantedKey.IndexOf('*');
        if (grantedKey.Length == 0 || (wildcard >= 0 && wildcard != grantedKey.Length - 1)
            || !ProcessRoles.Contains(grantedRole, StringComparer.Ordinal))
            return false;

        role = grantedRole;
        key = grantedKey;
        return true;
    }

    // Once per value: the scope is computed on every request of the caller.
    private void ReportInvalidGrant(string value)
    {
        if (_reportedGrants.Count < MaxReportedGrants && _reportedGrants.TryAdd(value, true))
            LogInvalidGrant(value, _claim);
    }

    [LoggerMessage(EventId = 14801, Level = LogLevel.Information,
        Message = "Process roles enabled: {Enabled} (claim {Claim})")]
    private partial void LogProcessRoles(bool enabled, string claim);

    [LoggerMessage(EventId = 14802, Level = LogLevel.Warning,
        Message = "Process role '{Grant}' in claim {Claim} grants nothing: expected role:key with a role of admin, operator, viewer, starter, deployer or debugger, and a key that is exact, a prefix ending in '*', or '*'")]
    private partial void LogInvalidGrant(string grant, string claim);

    [LoggerMessage(EventId = 14803, Level = LogLevel.Warning,
        Message = "{Operation} refused: process '{ProcessDefinitionKey}' is outside the process roles of client {Client}")]
    private partial void LogProcessRefused(string operation, string processDefinitionKey, string? client);

    [LoggerMessage(EventId = 14804, Level = LogLevel.Information,
        Message = "{Operation}: {Id} is unknown or outside the process roles of client {Client}")]
    private partial void LogIdNotInScope(string operation, Guid id, string? client);
}
