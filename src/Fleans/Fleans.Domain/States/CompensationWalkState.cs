namespace Fleans.Domain.States;

/// <summary>
/// Tracks the in-progress state of a compensation walk.
/// There is at most one active walk per scope; a throw that reaches a scope with a running walk
/// waits in <see cref="QueuedThrows"/> (#1141).
/// Walk progress is derived from <see cref="WorkflowInstanceState.CompensationLog"/> entries
/// (via <see cref="CompletedActivitySnapshot.IsCompensated"/>) rather than a separate
/// "remaining" list, keeping the state event-sourcing safe.
/// </summary>
[GenerateSerializer]
public class CompensationWalkState
{
    private CompensationWalkState() { }

    public CompensationWalkState(Guid? scopeId, string? targetActivityRef, Guid throwerActivityInstanceId)
    {
        ScopeId = scopeId;
        TargetActivityRef = targetActivityRef;
        ThrowerActivityInstanceId = throwerActivityInstanceId;
    }

    [Id(0)]
    public Guid? ScopeId { get; private set; }

    [Id(1)]
    public string? TargetActivityRef { get; private set; }

    /// <summary>
    /// The instance ID of the compensation handler activity currently executing.
    /// Null when no handler is actively running.
    /// </summary>
    [Id(2)]
    public Guid? CurrentHandlerInstanceId { get; private set; }

    /// <summary>
    /// The instance ID of the throw/end event that initiated this walk.
    /// Used to complete the thrower and resume its outgoing flow after the walk finishes.
    /// </summary>
    [Id(3)]
    public Guid ThrowerActivityInstanceId { get; private set; }

    /// <summary>
    /// The activity instance whose snapshot the current handler compensates. A loop or a
    /// multi-instance activity has several snapshots with one definition id (#841).
    /// </summary>
    [Id(4)]
    public Guid? CurrentCompensatedActivityInstanceId { get; private set; }

    /// <summary>
    /// Throws that reached this scope while the walk was running, in arrival order. Each is
    /// dispatched again when the walk completes: it then finds only what this walk left
    /// uncompensated (#1141).
    /// </summary>
    [Id(5)]
    public List<QueuedCompensationThrow> QueuedThrows { get; private set; } = new();

    internal void Queue(QueuedCompensationThrow queued) => QueuedThrows.Add(queued);

    internal void SetCurrentHandler(Guid handlerInstanceId, Guid compensatedActivityInstanceId)
    {
        CurrentHandlerInstanceId = handlerInstanceId;
        CurrentCompensatedActivityInstanceId = compensatedActivityInstanceId;
    }

    internal void ClearCurrentHandler()
        => CurrentHandlerInstanceId = null;
}

/// <summary>A compensation throw waiting for the running walk of its scope (#1141).</summary>
[GenerateSerializer]
public record QueuedCompensationThrow(
    [property: Id(0)] Guid ThrowerActivityInstanceId,
    [property: Id(1)] string? TargetActivityRef);
