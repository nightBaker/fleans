using System.Dynamic;
using Fleans.Domain.Activities;
using Fleans.Domain.Events;
using Fleans.Domain.InstanceMigration;

namespace Fleans.Domain.States;

[GenerateSerializer, OmitDefaultMemberValues]
public class WorkflowInstanceState
{
    [Id(0)]
    public Guid Id { get; private set; }

    [Id(2)]
    public List<ActivityInstanceEntry> Entries { get; private set; } = new();

    [Id(3)]
    public List<WorkflowVariablesState> VariableStates { get; private set; } = new();

    // Serialize the backing fields directly: calling the getters would allocate every unused
    // collection on the first snapshot. Omit null fields so older readers keep their defaults.
    [Id(4)] private List<ConditionSequenceState>? _conditionSequenceStates;
    [Id(13)] private List<GatewayForkState>? _gatewayForks;
    [Id(14)] private Dictionary<Guid, UserTaskMetadata>? _userTasks;
    [Id(15)] private List<TimerCycleTrackingState>? _timerCycleTracking;
    [Id(17)] private List<ComplexGatewayJoinState>? _complexGatewayJoinStates;
    [Id(18)] private Dictionary<Guid, TransactionOutcomeRecord>? _transactionOutcomes;
    [Id(20)] private List<CompletedActivitySnapshot>? _compensationLog;
    [Id(23)] private List<ConditionalEventWatcherState>? _conditionalWatchers;
    [Id(24)] private Dictionary<Guid, Guid>? _scopeHostExecutionScopes;
    [Id(25)] private Dictionary<Guid, CompensationWalkState>? _activeCompensationWalks;
    [Id(26)] private Dictionary<string, PendingExternalEventPayload>? _pendingOperations;
    [Id(27)] private Dictionary<string, PendingEventResult?>? _appliedOperations;
    [Id(30)] private Dictionary<Guid, Guid>? _detachedScopes;
    [Id(32)] private List<MigrationRecord>? _migrations;
    [Id(33)] private List<AppliedMessageDelivery>? _appliedMessageDeliveries;
    [Id(34)] private List<SubscribedMessage>? _subscribedMessages;

    public List<ConditionSequenceState> ConditionSequenceStates => _conditionSequenceStates ??= new();

    [Id(5)]
    public bool IsStarted { get; private set; }

    [Id(6)]
    public bool IsCompleted { get; private set; }

    [Id(19)]
    public bool IsCancelled { get; private set; }

    /// <summary>
    /// True when the instance terminated because an unhandled activity failure left it with
    /// no live tokens (#762). Like <see cref="IsCancelled"/>, a failed instance is also
    /// <see cref="IsCompleted"/> (terminal) — check this flag to tell success from failure.
    /// </summary>
    [Id(28)]
    public bool IsFailed { get; private set; }

    [Id(7)]
    public DateTimeOffset? CreatedAt { get; private set; }

    [Id(8)]
    public DateTimeOffset? ExecutionStartedAt { get; private set; }

    [Id(9)]
    public DateTimeOffset? CompletedAt { get; private set; }

    [Id(10)]
    public string? ProcessDefinitionId { get; private set; }

    [Id(11)]
    public Guid? ParentWorkflowInstanceId { get; private set; }

    [Id(12)]
    public string? ParentActivityId { get; private set; }

    /// <summary>
    /// Optional caller-supplied business identifier (an order number, a contract id) set at
    /// start and immutable afterwards (#824). Not inherited by call-activity children.
    /// </summary>
    [Id(29)]
    public string? BusinessId { get; private set; }

    public List<GatewayForkState> GatewayForks => _gatewayForks ??= new();

    public Dictionary<Guid, UserTaskMetadata> UserTasks => _userTasks ??= new();

    public List<TimerCycleTrackingState> TimerCycleTracking => _timerCycleTracking ??= new();

    // Runtime caches — NOT serialized by Orleans, NOT persisted by EF Core.
    // Lazily rebuilt from Entries list after deserialization or grain activation.
    [field: NonSerialized]
    private Dictionary<Guid, ActivityInstanceEntry>? _entriesById;

    [field: NonSerialized]
    private HashSet<Guid>? _activeEntryIds;

    [field: NonSerialized]
    private Dictionary<Guid, List<ActivityInstanceEntry>>? _entriesByScope;

    private Dictionary<Guid, ActivityInstanceEntry> EntriesById
    {
        get
        {
            if (_entriesById == null) RebuildCaches();
            return _entriesById!;
        }
    }

    private HashSet<Guid> ActiveEntryIds
    {
        get
        {
            if (_activeEntryIds == null) RebuildCaches();
            return _activeEntryIds!;
        }
    }

    private void RebuildCaches()
    {
        _entriesById = Entries.ToDictionary(e => e.ActivityInstanceId);
        _activeEntryIds = Entries
            .Where(e => !e.IsCompleted)
            .Select(e => e.ActivityInstanceId)
            .ToHashSet();
    }

    public List<ComplexGatewayJoinState> ComplexGatewayJoinStates => _complexGatewayJoinStates ??= new();

    // Transaction Sub-Process outcome tracking. In-memory — excluded from EF Core schema
    // (see FleanModelConfiguration). Populated from grain snapshot if present, otherwise
    // rebuilt from TransactionOutcomeSet events on activation.
    public Dictionary<Guid, TransactionOutcomeRecord> TransactionOutcomes => _transactionOutcomes ??= new();

    public List<ConditionalEventWatcherState> ConditionalWatchers => _conditionalWatchers ??= new();

    /// <summary>
    /// Maps each open SubProcess (and Transaction) host's ActivityInstanceId →
    /// its own execution-scope variables id. Populated by the
    /// <c>ScopeHostExecutionScopeOpened</c> projection; pruned by
    /// <c>ApplyActivityCompleted</c>/<c>ApplyActivityCancelled</c> for SubProcess
    /// hosts. In-memory — excluded from EF Core schema; rebuilt from the event
    /// log on activation, like <see cref="TransactionOutcomes"/>.
    /// </summary>
    public Dictionary<Guid, Guid> ScopeHostExecutionScopes => _scopeHostExecutionScopes ??= new();

    /// <summary>
    /// Append-only log of completed, compensable activities (those with a CompensationBoundaryEvent attached).
    /// Keyed implicitly by ScopeId on each entry. Used as input to compensation walks.
    /// </summary>
    public List<CompletedActivitySnapshot> CompensationLog => _compensationLog ??= new();

    /// <summary>Global monotonic counter for assigning CompletedAtSequence to compensation snapshots.</summary>
    [Id(21)]
    public int NextCompensationSequence { get; private set; }

    /// <summary>
    /// Active compensation walks keyed by scope id. <see cref="Guid.Empty"/> is the root-scope sentinel.
    /// Rebuilt from <c>CompensationWalkStarted</c> and the walk's closing event
    /// (<c>CompensationWalkCompleted</c> / <c>Failed</c> / <c>Aborted</c>) on replay.
    /// </summary>
    public Dictionary<Guid, CompensationWalkState> ActiveCompensationWalks => _activeCompensationWalks ??= new();

    /// <summary>
    /// Pending external events (child completed/failed/escalation, signal delivery) that have been
    /// enqueued via <c>PendingEventEnqueued</c> but not yet drained. Keyed by op-key. Rebuilt from the
    /// event log on activation (like <see cref="TransactionOutcomes"/>); the in-memory queue's fresh
    /// TaskCompletionSources are minted from this on reactivation. Issue #657.
    /// </summary>
    public Dictionary<string, PendingExternalEventPayload> PendingOperations => _pendingOperations ??= new();

    /// <summary>
    /// Dedup ledger for caller-retried operations: op-key → durable outcome (null for void ops).
    /// Populated only by the three retried methods (child completed/failed/escalation) via
    /// <c>PendingEventApplied</c>; consulted on retry to short-circuit double-apply. Cleared on
    /// terminal state (the existing IsCompleted stale guard protects post-completion retries). Issue #657.
    /// </summary>
    public Dictionary<string, PendingEventResult?> AppliedOperations => _appliedOperations ??= new();

    /// <summary>
    /// Running boundary and escalation branches' clones → the scope each was cloned from. Unlike a
    /// gateway branch's clone, no join merges and removes them, so <c>TrimEndedDetachedScopes</c>
    /// reduces each to what its branch changed when the branch ends (#861). In-memory — excluded
    /// from EF Core schema.
    /// </summary>
    public Dictionary<Guid, Guid> DetachedScopes => _detachedScopes ??= new();

    /// <summary>
    /// Finished history was removed from this state (<see cref="RemoveFinishedHistory"/>, #1050), so
    /// the whole history is only in the journal. Set by no event: a replay from the start rebuilds
    /// the whole history and leaves it false, a replay on top of a pruned snapshot keeps it.
    /// In-memory — excluded from EF Core schema.
    /// </summary>
    [Id(31)]
    public bool HasPrunedHistory { get; private set; }

    /// <summary>
    /// The migrations this instance went through, oldest first (#1069). Used to make a repeated
    /// migration a no-op and to translate callbacks addressed to a renamed element (a timer, a
    /// message, a child instance reporting back) to the element's current id. In-memory —
    /// excluded from EF Core schema; the history view reads it from the journal.
    /// </summary>
    public List<MigrationRecord> Migrations => _migrations ??= new();

    /// <summary>
    /// The last <see cref="MessageDeliveriesKeptPerListener"/> message deliveries each listener
    /// applied, by the correlation grain's operation id (#1155). A delivery whose call failed after
    /// the instance applied it is retried with the same id; finding it here, the instance
    /// acknowledges the retry instead of firing a non-interrupting boundary or event sub-process
    /// again. The oldest row of a listener goes when a newer delivery is recorded; rows of finished
    /// hosts are pruned with finished history. In-memory — excluded from EF Core schema.
    /// </summary>
    public List<AppliedMessageDelivery> AppliedMessageDeliveries => _appliedMessageDeliveries ??= new();

    /// <summary>
    /// The correlation key each message listener subscribed with (#1258). The key is read from the
    /// variables once, when the listener subscribes; re-arming and unsubscribing it use the key kept
    /// here, so a correlation variable that changes while the listener waits cannot point them at
    /// another key. Rows of finished hosts are pruned with finished history. In-memory — excluded
    /// from EF Core schema.
    /// </summary>
    public List<SubscribedMessage> SubscribedMessages => _subscribedMessages ??= new();

    // ── Pending external events (issue #657) ────────────────────────────────────────

    public void AddPendingOperation(string opKey, PendingExternalEventPayload payload)
    {
        PendingOperations[opKey] = payload;
    }

    public void RemovePendingOperation(string opKey)
    {
        PendingOperations.Remove(opKey);
    }

    public void RecordAppliedOperation(string opKey, PendingEventResult? result)
    {
        AppliedOperations[opKey] = result;
    }

    public void ClearAppliedOperations()
    {
        AppliedOperations.Clear();
    }

    public bool TryGetAppliedOperation(string opKey, out PendingEventResult? result)
        => AppliedOperations.TryGetValue(opKey, out result);

    public bool HasPendingOperation(string opKey) => PendingOperations.ContainsKey(opKey);

    /// <summary>
    /// How many applied deliveries a listener remembers: a repeat still finds its record after this
    /// many minus one later messages to the same listener (a multiple boundary's messages share one).
    /// </summary>
    public const int MessageDeliveriesKeptPerListener = 10;

    public void RecordMessageDelivery(Guid hostActivityInstanceId, string activityId, string operationId)
    {
        var listener = AppliedMessageDeliveries
            .Where(d => d.HostActivityInstanceId == hostActivityInstanceId && d.ActivityId == activityId)
            .ToList();
        foreach (var oldest in listener.Take(listener.Count - MessageDeliveriesKeptPerListener + 1))
            AppliedMessageDeliveries.Remove(oldest);
        AppliedMessageDeliveries.Add(new AppliedMessageDelivery(hostActivityInstanceId, activityId, operationId));
    }

    public bool IsMessageDeliveryApplied(Guid hostActivityInstanceId, string activityId, string operationId)
        => AppliedMessageDeliveries.Any(d =>
            d.HostActivityInstanceId == hostActivityInstanceId
            && d.ActivityId == activityId
            && d.OperationId == operationId);

    /// <summary>
    /// Drops the delivery records of hosts no longer active (pruned at snapshots, like finished
    /// entries): any delivery to such a host is stale whether or not its row is left.
    /// </summary>
    public int RemoveMessageDeliveriesOfFinishedHosts()
        => AppliedMessageDeliveries.RemoveAll(d => d.HostActivityInstanceId != Id && !HasActiveEntry(d.HostActivityInstanceId));

    /// <summary>Records the key a listener subscribed with, replacing the one it had.</summary>
    public void RecordSubscribedMessage(
        Guid hostActivityInstanceId, string activityId, string messageName, string correlationKey)
    {
        SubscribedMessages.RemoveAll(s =>
            s.HostActivityInstanceId == hostActivityInstanceId
            && s.ActivityId == activityId
            && s.MessageName == messageName);
        SubscribedMessages.Add(new SubscribedMessage(hostActivityInstanceId, activityId, messageName, correlationKey));
    }

    /// <summary>The key the listener subscribed with; null when it never subscribed.</summary>
    public string? FindSubscribedMessageKey(Guid hostActivityInstanceId, string activityId, string messageName)
        => SubscribedMessages.FirstOrDefault(s =>
            s.HostActivityInstanceId == hostActivityInstanceId
            && s.ActivityId == activityId
            && s.MessageName == messageName)?.CorrelationKey;

    /// <summary>
    /// Drops the subscription keys of hosts no longer active (pruned at snapshots, like finished
    /// entries): a host unsubscribes in the turn it finishes, so nothing reads its rows afterwards.
    /// </summary>
    public int RemoveSubscribedMessagesOfFinishedHosts()
        => SubscribedMessages.RemoveAll(s => s.HostActivityInstanceId != Id && !HasActiveEntry(s.HostActivityInstanceId));

    public IEnumerable<ActivityInstanceEntry> GetActiveActivities()
        => ActiveEntryIds.Select(id => EntriesById[id]);

    public IEnumerable<ActivityInstanceEntry> GetCompletedActivities()
        => Entries.Where(e => e.IsCompleted);

    public ActivityInstanceEntry? GetFirstActive(string activityId)
        => ActiveEntryIds.Select(id => EntriesById[id])
            .FirstOrDefault(e => e.ActivityId == activityId);

    public bool HasActiveEntry(Guid activityInstanceId)
        => ActiveEntryIds.Contains(activityInstanceId);

    public bool HasActiveChildrenInScope(Guid scopeId)
        => FindEntriesInScope(scopeId)?.Exists(static entry => !entry.IsCompleted) == true;

    public ActivityInstanceEntry GetActiveEntry(Guid activityInstanceId)
        => ActiveEntryIds.Contains(activityInstanceId)
            ? EntriesById[activityInstanceId]
            : throw new InvalidOperationException($"Active entry for activity instance '{activityInstanceId}' not found");

    public ActivityInstanceEntry GetEntry(Guid activityInstanceId)
        => EntriesById.TryGetValue(activityInstanceId, out var entry)
            ? entry
            : throw new InvalidOperationException($"Entry for activity instance '{activityInstanceId}' not found");

    public ActivityInstanceEntry? FindEntry(Guid activityInstanceId)
        => EntriesById.GetValueOrDefault(activityInstanceId);

    public List<ActivityInstanceEntry> GetEntriesInScope(Guid scopeId)
        => FindEntriesInScope(scopeId)?.ToList() ?? [];

    private List<ActivityInstanceEntry>? FindEntriesInScope(Guid scopeId)
    {
        if (_entriesByScope is null)
        {
            _entriesByScope = new();
            foreach (var entry in Entries)
                IndexScopeEntry(_entriesByScope, entry);
        }

        return _entriesByScope.GetValueOrDefault(scopeId);
    }

    private static void IndexScopeEntry(
        Dictionary<Guid, List<ActivityInstanceEntry>> index, ActivityInstanceEntry entry)
    {
        if (entry.ScopeId is not { } scopeId)
            return;

        if (!index.TryGetValue(scopeId, out var entries))
        {
            entries = [];
            index.Add(scopeId, entries);
        }
        entries.Add(entry);
    }

    internal IReadOnlyDictionary<Guid, ActivityInstanceEntry> GetEntriesByIdCache() => EntriesById;

    /// <summary>
    /// Removes the finished entries <paramref name="keep"/> rejects, and the condition results of
    /// gateways that finished without an error. The journal still holds them all.
    /// </summary>
    /// <param name="keep">Asked about each finished entry. May read entries; removal happens after.</param>
    /// <returns>How many entries and condition results were removed.</returns>
    public (int Entries, int ConditionResults) RemoveFinishedHistory(Func<ActivityInstanceEntry, bool> keep)
    {
        var conditionResults = ConditionSequenceStates.RemoveAll(c =>
            FindEntry(c.GatewayActivityInstanceId) is not { } gateway
            || (gateway.IsCompleted && gateway.ErrorCode is null));

        var removed = Entries.Where(e => e.IsCompleted && !keep(e)).ToHashSet();
        if (removed.Count > 0)
        {
            Entries.RemoveAll(removed.Contains);
            _entriesById = null;
            _activeEntryIds = null;
            _entriesByScope = null;
        }

        if (removed.Count > 0 || conditionResults > 0)
            HasPrunedHistory = true;
        return (removed.Count, conditionResults);
    }

    public void CompleteEntry(Guid activityInstanceId, DateTimeOffset at)
    {
        var entry = GetActiveEntry(activityInstanceId);
        entry.Complete(at);
        ActiveEntryIds.Remove(activityInstanceId);
    }

    public void FailEntry(Guid activityInstanceId, string errorCode, string errorMessage, DateTimeOffset at)
    {
        var entry = GetActiveEntry(activityInstanceId);
        entry.Fail(errorCode, errorMessage, at);
        ActiveEntryIds.Remove(activityInstanceId);
    }

    public void CancelEntry(Guid activityInstanceId, string reason, DateTimeOffset at)
    {
        var entry = GetActiveEntry(activityInstanceId);
        entry.Cancel(reason, at);
        ActiveEntryIds.Remove(activityInstanceId);
    }

    public Guid GetRootVariablesId()
        => VariableStates.First().Id;

    public WorkflowVariablesState GetVariableState(Guid id)
        => VariableStates.FirstOrDefault(v => v.Id == id)
            ?? throw new InvalidOperationException($"Variable state '{id}' not found");

    public IEnumerable<ConditionSequenceState> GetConditionSequenceStatesForGateway(Guid gatewayActivityInstanceId)
        => ConditionSequenceStates.Where(c => c.GatewayActivityInstanceId == gatewayActivityInstanceId);

    public void Initialize(Guid id, string? processDefinitionId, Guid variablesId, DateTimeOffset createdAt, string? businessId = null)
    {
        Id = id;
        ProcessDefinitionId = processDefinitionId;
        BusinessId = businessId;
        CreatedAt = createdAt;
        VariableStates.Add(new WorkflowVariablesState(variablesId, id));
    }

    public void SetParentInfo(Guid parentWorkflowInstanceId, string parentActivityId)
    {
        ParentWorkflowInstanceId = parentWorkflowInstanceId;
        ParentActivityId = parentActivityId;
    }

    public void Start(DateTimeOffset at)
    {
        if (IsStarted)
            throw new InvalidOperationException("Workflow is already started");
        
        ExecutionStartedAt = at;
        IsStarted = true;
    }

    public void Complete(DateTimeOffset at)
    {
        if (IsCompleted)
            throw new InvalidOperationException("Workflow is already completed");

        GatewayForks.Clear();
        ComplexGatewayJoinStates.Clear();
        AppliedOperations.Clear(); // dedup ledger GC: bounded to instance lifetime (#657, Q1')
        CompletedAt = at;
        IsCompleted = true;
    }

    public void Cancel(DateTimeOffset at)
    {
        if (IsCompleted)
            return; // already terminated — cancellation after completion is a no-op

        GatewayForks.Clear();
        ComplexGatewayJoinStates.Clear();
        AppliedOperations.Clear(); // dedup ledger GC: bounded to instance lifetime (#657, Q1')
        CompletedAt = at;
        IsCompleted = true;
        IsCancelled = true;
    }

    /// <summary>
    /// Terminal failure: the instance can make no further progress because an unhandled
    /// activity failure consumed its last token. Mirrors <see cref="Cancel"/> — marks the
    /// instance terminal (IsCompleted + CompletedAt) and sets <see cref="IsFailed"/>.
    /// </summary>
    public void Fail(DateTimeOffset at)
    {
        if (IsCompleted)
            return; // already terminated — a late failure after termination is a no-op

        GatewayForks.Clear();
        ComplexGatewayJoinStates.Clear();
        AppliedOperations.Clear(); // dedup ledger GC: bounded to instance lifetime (#657, Q1')
        CompletedAt = at;
        IsCompleted = true;
        IsFailed = true;
    }

    public void AddCloneOfVariableState(Guid newScopeId, Guid sourceScopeId, bool detached = false)
    {
        var source = VariableStates.First(v => v.Id == sourceScopeId);
        var clonedState = new WorkflowVariablesState(newScopeId, Id, source.ParentVariablesId);
        clonedState.Merge(source.Variables);

        VariableStates.Add(clonedState);
        if (detached)
            DetachedScopes[newScopeId] = sourceScopeId;
    }

    public void AddChildVariableState(Guid childId, Guid parentVariablesId)
    {
        var childState = new WorkflowVariablesState(childId, Id, parentVariablesId);
        VariableStates.Add(childState);
    }

    public void AddConditionSequenceStates(Guid activityInstanceId, string[] sequenceFlowIds)
    {
        var sequenceStates = sequenceFlowIds.Select(id =>
            new ConditionSequenceState(id, activityInstanceId, Id));
        ConditionSequenceStates.AddRange(sequenceStates);
    }

    public void CompleteEntry(Guid activityInstanceId, ExpandoObject variables, Guid variablesId, DateTimeOffset at)
    {
        // Resolve the scope first: a missing scope must not leave the entry completed.
        var scope = GetVariableState(variablesId);
        CompleteEntry(activityInstanceId, at);
        scope.Merge(variables);
    }

    public void ExecuteEntry(Guid activityInstanceId, DateTimeOffset at)
    {
        GetActiveEntry(activityInstanceId).Execute(at);
    }

    public void ResetEntryExecuting(Guid activityInstanceId)
    {
        GetActiveEntry(activityInstanceId).ResetExecuting();
    }

    public void SetEntryMultiInstanceTotal(Guid activityInstanceId, int total)
    {
        GetActiveEntry(activityInstanceId).SetMultiInstanceTotal(total);
    }

    public void SetEntryChildWorkflowInstanceId(Guid activityInstanceId, Guid childWorkflowInstanceId)
    {
        GetActiveEntry(activityInstanceId).SetChildWorkflowInstanceId(childWorkflowInstanceId);
    }

    public void AddEntries(IEnumerable<ActivityInstanceEntry> entries)
    {
        if (_entriesById is null && _entriesByScope is null)
        {
            Entries.AddRange(entries);
            return;
        }

        var added = entries.ToList();
        Entries.AddRange(added);
        foreach (var entry in added)
        {
            if (_entriesById is not null)
            {
                _entriesById[entry.ActivityInstanceId] = entry;
                _activeEntryIds!.Add(entry.ActivityInstanceId);
            }
            if (_entriesByScope is not null)
                IndexScopeEntry(_entriesByScope, entry);
        }
    }

    public void SetConditionSequenceResult(Guid activityInstanceId, string sequenceId, bool result)
    {
        var sequence = ConditionSequenceStates
            .FirstOrDefault(c => c.GatewayActivityInstanceId == activityInstanceId
                && c.ConditionalSequenceFlowId == sequenceId)
            ?? throw new InvalidOperationException("Sequence not found");

        sequence.SetResult(result);
    }

    public void MergeState(Guid variablesId, ExpandoObject variables)
    {
        GetVariableState(variablesId).Merge(variables);
    }

    public void RemoveVariableStates(IEnumerable<Guid> variableStateIds)
    {
        var idsToRemove = new HashSet<Guid>(variableStateIds);
        VariableStates.RemoveAll(vs => idsToRemove.Contains(vs.Id));
        foreach (var id in idsToRemove)
            DetachedScopes.Remove(id);
    }

    public void TrimDetachedScope(Guid scopeId, IEnumerable<string> removedNames)
    {
        GetVariableState(scopeId).Remove(removedNames);
        DetachedScopes.Remove(scopeId);
    }

    public ExpandoObject GetMergedVariables(Guid variablesStateId)
    {
        var scopes = new List<ExpandoObject>();
        var current = GetVariableState(variablesStateId);
        while (current is not null)
        {
            scopes.Add(current.Variables);
            current = current.ParentVariablesId.HasValue
                ? GetVariableState(current.ParentVariablesId.Value)
                : null;
        }

        var merged = new ExpandoObject();
        var mergedDict = (IDictionary<string, object?>)merged;
        for (var i = scopes.Count - 1; i >= 0; i--)
        {
            var dict = (IDictionary<string, object?>)scopes[i];
            foreach (var kvp in dict)
                mergedDict[kvp.Key] = kvp.Value;
        }
        return merged;
    }

    public object? GetVariable(Guid variablesStateId, string variableName)
    {
        var current = GetVariableState(variablesStateId);
        while (current is not null)
        {
            var dict = (IDictionary<string, object?>)current.Variables;
            if (dict.TryGetValue(variableName, out var value))
                return value;

            current = current.ParentVariablesId.HasValue
                ? GetVariableState(current.ParentVariablesId.Value)
                : null;
        }
        return null;
    }

    public GatewayForkState CreateGatewayFork(Guid forkInstanceId, Guid? consumedTokenId)
    {
        var fork = new GatewayForkState(forkInstanceId, consumedTokenId, Id);
        GatewayForks.Add(fork);
        return fork;
    }

    public GatewayForkState? FindGatewayFork(Guid forkInstanceId)
        => GatewayForks.FirstOrDefault(f => f.ForkInstanceId == forkInstanceId);

    public GatewayForkState GetGatewayFork(Guid forkInstanceId)
        => GatewayForks.First(f => f.ForkInstanceId == forkInstanceId);

    public void AddTokenToFork(Guid forkInstanceId, Guid tokenId)
    {
        var fork = GetGatewayFork(forkInstanceId);
        fork.CreatedTokenIds.Add(tokenId);
    }

    public GatewayForkState? FindForkByToken(Guid tokenId)
        => GatewayForks.FirstOrDefault(f => f.CreatedTokenIds.Contains(tokenId));

    public void RemoveGatewayFork(Guid forkInstanceId)
    {
        GatewayForks.RemoveAll(f => f.ForkInstanceId == forkInstanceId);
    }

    public TimerDefinition? GetTimerCycleState(Guid hostActivityInstanceId, string timerActivityId)
        => FindTimerTracking(hostActivityInstanceId, timerActivityId)?.ToTimerDefinition();

    public TimerCycleTrackingState? FindTimerTracking(Guid hostActivityInstanceId, string timerActivityId)
        => TimerCycleTracking
            .FirstOrDefault(t => t.HostActivityInstanceId == hostActivityInstanceId && t.TimerActivityId == timerActivityId);

    /// <summary>
    /// Drops the tracking of timers whose host is no longer active (pruned at snapshots, like
    /// finished entries): any tick for such a host is stale whether or not its row is left.
    /// </summary>
    public int RemoveTimerTrackingOfFinishedHosts()
        => TimerCycleTracking.RemoveAll(t => t.HostActivityInstanceId != Id && !HasActiveEntry(t.HostActivityInstanceId));

    public void SetTimerCycleState(
        Guid hostActivityInstanceId, string timerActivityId, TimerDefinition? definition, DateTimeOffset? firedDueAt = null)
    {
        var existing = FindTimerTracking(hostActivityInstanceId, timerActivityId);

        if (definition is null)
        {
            if (existing is not null)
            {
                TimerCycleTracking.Remove(existing);
            }
        }
        else if (existing is not null)
        {
            existing.UpdateFrom(definition, firedDueAt);
        }
        else
        {
            TimerCycleTracking.Add(new TimerCycleTrackingState(hostActivityInstanceId, timerActivityId, definition, Id, firedDueAt));
        }
    }

    public ComplexGatewayJoinState? GetComplexGatewayJoinState(string gatewayActivityId, Guid? scopeId)
        => ComplexGatewayJoinStates.FirstOrDefault(s => s.GatewayActivityId == gatewayActivityId && s.ScopeId == scopeId);

    public void CreateComplexGatewayJoinState(string gatewayActivityId, Guid? scopeId, Guid firstActivityInstanceId, string activationCondition, Guid workflowInstanceId)
    {
        var newState = new ComplexGatewayJoinState(gatewayActivityId, firstActivityInstanceId, activationCondition, workflowInstanceId, scopeId);
        ComplexGatewayJoinStates.Add(newState);
    }

    private ComplexGatewayJoinState GetRequiredComplexGatewayJoinState(string gatewayActivityId, Guid? scopeId)
        => GetComplexGatewayJoinState(gatewayActivityId, scopeId)
            ?? throw new InvalidOperationException($"ComplexGatewayJoinState not found for gateway '{gatewayActivityId}'");

    public void IncrementComplexGatewayTokenCount(string gatewayActivityId, Guid? scopeId)
        => GetRequiredComplexGatewayJoinState(gatewayActivityId, scopeId).IncrementTokenCount();

    public void MarkComplexGatewayJoinFired(string gatewayActivityId, Guid? scopeId, int? expectedTokenCount)
        => GetRequiredComplexGatewayJoinState(gatewayActivityId, scopeId).MarkFired(expectedTokenCount);

    public void RemoveComplexGatewayJoinState(string gatewayActivityId, Guid? scopeId)
    {
        ComplexGatewayJoinStates.RemoveAll(s => s.GatewayActivityId == gatewayActivityId && s.ScopeId == scopeId);
    }

    public void AddConditionalWatcher(Guid activityInstanceId, string activityId,
        string conditionExpression, Guid variablesId)
    {
        ConditionalWatchers.Add(new ConditionalEventWatcherState
        {
            ActivityInstanceId = activityInstanceId,
            ActivityId = activityId,
            ConditionExpression = conditionExpression,
            VariablesId = variablesId,
            LastEvaluatedResult = false
        });
    }

    public void RemoveConditionalWatcher(Guid activityInstanceId)
    {
        ConditionalWatchers.RemoveAll(w => w.ActivityInstanceId == activityInstanceId);
    }

    public void UpdateConditionalWatcherResult(Guid activityInstanceId, bool result)
    {
        var watcher = ConditionalWatchers.FirstOrDefault(w => w.ActivityInstanceId == activityInstanceId);
        if (watcher != null)
        {
            watcher.LastEvaluatedResult = result;
        }
    }

    // ── Instance migration (#1069) ──────────────────────────────────────────────

    public bool HasMigration(string migrationId) => Migrations.Any(m => m.MigrationId == migrationId);

    /// <summary>
    /// Moves the instance to the target version: sets <see cref="ProcessDefinitionId"/> and renames
    /// the running state through the mapping. Finished entries keep the ids they ran with.
    /// </summary>
    public void ApplyMigration(
        string migrationId, string sourceProcessDefinitionId, string targetProcessDefinitionId,
        List<ActivityMapping> mappings, DateTimeOffset at)
    {
        ProcessDefinitionId = targetProcessDefinitionId;
        Migrations.Add(new MigrationRecord(migrationId, sourceProcessDefinitionId, targetProcessDefinitionId,
            mappings.ToList(), at));
        if (mappings.Count == 0)
            return;

        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var mapping in mappings)
            renames.TryAdd(mapping.SourceActivityId, mapping.TargetActivityId);
        string? Renamed(string id) => renames.TryGetValue(id, out var target) ? target : null;

        foreach (var entry in GetActiveActivities())
            if (Renamed(entry.ActivityId) is { } id) entry.RenameActivity(id);
        foreach (var timer in TimerCycleTracking)
            if (Renamed(timer.TimerActivityId) is { } id) timer.RenameActivity(id);
        for (var i = 0; i < SubscribedMessages.Count; i++)
            if (Renamed(SubscribedMessages[i].ActivityId) is { } id) SubscribedMessages[i] = SubscribedMessages[i] with { ActivityId = id };
        foreach (var watcher in ConditionalWatchers)
            if (Renamed(watcher.ActivityId) is { } id) watcher.ActivityId = id;
        foreach (var join in ComplexGatewayJoinStates)
            if (Renamed(join.GatewayActivityId) is { } id) join.RenameActivity(id);
        foreach (var snapshot in CompensationLog.Where(s => !s.IsCompensated))
            if (Renamed(snapshot.ActivityDefinitionId) is { } id) snapshot.RenameActivity(id);
    }

    /// <summary>
    /// The current id of an element a callback addresses by an id from before a migration — a
    /// timer reminder, a message or signal subscription, a child instance reporting back to its
    /// call activity. Follows every migration since; an id no migration renamed is returned as is.
    /// </summary>
    public string ResolveMigratedActivityId(string activityId)
    {
        foreach (var migration in Migrations)
        {
            foreach (var mapping in migration.Mappings)
            {
                if (mapping.SourceActivityId == activityId)
                {
                    activityId = mapping.TargetActivityId;
                    break;
                }
            }
        }
        return activityId;
    }

    // ── Compensation ────────────────────────────────────────────────────────────────

    public void AddCompensationSnapshot(CompletedActivitySnapshot snapshot)
    {
        CompensationLog.Add(snapshot);
        NextCompensationSequence++;
    }

    public void MarkSnapshotCompensated(Guid compensatedActivityInstanceId)
    {
        var snapshot = CompensationLog
            .FirstOrDefault(s => s.ActivityInstanceId == compensatedActivityInstanceId && !s.IsCompensated);
        snapshot?.MarkCompensated();
    }

    public void StartCompensationWalk(Guid? scopeId, CompensationWalkState walk)
    {
        ActiveCompensationWalks[scopeId ?? Guid.Empty] = walk;
    }

    public void QueueCompensationThrow(Guid? scopeId, QueuedCompensationThrow queued)
        => GetCompensationWalk(scopeId)?.Queue(queued);

    public void ClearCompensationWalk(Guid? scopeId)
    {
        ActiveCompensationWalks.Remove(scopeId ?? Guid.Empty);
    }

    public CompensationWalkState? GetCompensationWalk(Guid? scopeId)
        => ActiveCompensationWalks.TryGetValue(scopeId ?? Guid.Empty, out var w) ? w : null;

    /// <summary>
    /// Returns the walk that has an active handler, or null if none.
    /// At most one walk has a non-null <c>CurrentHandlerInstanceId</c> at any time.
    /// </summary>
    public CompensationWalkState? GetActiveWalkWithHandler()
        => ActiveCompensationWalks.Values.FirstOrDefault(w => w.CurrentHandlerInstanceId != null);

    public void SetCompensationHandlerInstanceId(Guid? scopeId, Guid handlerInstanceId, Guid compensatedActivityInstanceId)
    {
        GetCompensationWalk(scopeId)?.SetCurrentHandler(handlerInstanceId, compensatedActivityInstanceId);
    }

    public void MarkCurrentHandlerEntry(Guid entryInstanceId)
    {
        var entry = GetActiveEntry(entryInstanceId);
        entry.MarkAsCompensationHandler();
    }

    /// <summary>
    /// Returns true if the given activity instance is an active compensation handler entry.
    /// Used by the walk advancement logic to detect completion of the current handler
    /// without querying the full scope-completion check.
    /// </summary>
    public bool HasActiveCompensationHandler(Guid handlerInstanceId)
        => ActiveEntryIds.Contains(handlerInstanceId);
}

/// <summary>
/// A message delivery a subscription — <paramref name="HostActivityInstanceId"/> (the instance id
/// for a root event sub-process) + <paramref name="ActivityId"/> — applied (#1155).
/// </summary>
[GenerateSerializer]
public sealed record AppliedMessageDelivery(
    [property: Id(0)] Guid HostActivityInstanceId,
    [property: Id(1)] string ActivityId,
    [property: Id(2)] string OperationId);

/// <summary>
/// The correlation key a message listener — <paramref name="HostActivityInstanceId"/> (the instance
/// id for a root event sub-process) + <paramref name="ActivityId"/> + <paramref name="MessageName"/>
/// (a multiple event waits for several) — subscribed with (#1258).
/// </summary>
/// <param name="CorrelationKey">The canonical correlation value (<see cref="MessageCorrelationValue"/>).</param>
[GenerateSerializer]
public sealed record SubscribedMessage(
    [property: Id(0)] Guid HostActivityInstanceId,
    [property: Id(1)] string ActivityId,
    [property: Id(2)] string MessageName,
    [property: Id(3)] string CorrelationKey);
