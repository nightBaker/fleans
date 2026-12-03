using Grpc.Core;

namespace Fleans.Application.ExternalTasks.Grpc;

/// <summary>
/// Who is calling the external-task worker service, and which task types it may run (#1168).
/// The host decides: <see cref="AllowAnyExternalTaskWorker"/> when authentication is off, a
/// token-based implementation in <c>Fleans.Api</c> when it is on. The gRPC endpoint's role policy
/// has already let the caller in; this narrows what it may subscribe to.
/// </summary>
public interface IExternalTaskWorkerAccess
{
    ExternalTaskWorkerCaller Resolve(ServerCallContext context);
}

/// <summary>
/// An authenticated worker caller. <see cref="Identity"/> is <c>null</c> without authentication;
/// a task dispatched to a caller with an identity can only be reported by the same identity.
/// </summary>
public sealed class ExternalTaskWorkerCaller
{
    private readonly IReadOnlyList<string>? _grants;

    /// <param name="identity">
    /// The caller's stable principal id (the token subject), or <c>null</c> when it is anonymous.
    /// Tasks are bound to it.
    /// </param>
    /// <param name="grants">
    /// Task-type grants, or <c>null</c> for every task type. A grant matches a task type exactly
    /// (case-insensitively, like pool keys), or ends in <c>*</c> and matches every task type —
    /// including a <c>scheme:*</c> wildcard subscription — starting with what precedes it.
    /// </param>
    /// <param name="displayName">What the catalog and logs show for the caller, such as its client id; defaults to <paramref name="identity"/>.</param>
    public ExternalTaskWorkerCaller(string? identity, IReadOnlyList<string>? grants, string? displayName = null)
    {
        Identity = identity;
        DisplayName = displayName ?? identity;
        _grants = grants;
    }

    /// <summary>Anonymous, every task type: authentication is off.</summary>
    public static ExternalTaskWorkerCaller Anonymous { get; } = new(null, null);

    public string? Identity { get; }

    public string? DisplayName { get; }

    public bool MayHandle(string taskType) =>
        _grants is null || _grants.Any(grant => Covers(grant, taskType));

    private static bool Covers(string grant, string taskType) =>
        grant.EndsWith('*')
            ? taskType.StartsWith(grant[..^1], StringComparison.OrdinalIgnoreCase)
            : string.Equals(grant, taskType, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Authentication off: every caller is anonymous and may run every task type.</summary>
public sealed class AllowAnyExternalTaskWorker : IExternalTaskWorkerAccess
{
    public ExternalTaskWorkerCaller Resolve(ServerCallContext context) => ExternalTaskWorkerCaller.Anonymous;
}
