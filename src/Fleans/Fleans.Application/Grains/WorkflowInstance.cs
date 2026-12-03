using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Aggregates;
using Fleans.Domain.Effects;
using Fleans.Domain.Events;
using Fleans.Domain.InstanceMigration;
using Fleans.Domain.States;
using Fleans.Application.Adapters;
using Fleans.Application.LifecycleEvents;
using Fleans.Application.Conditions;
using Fleans.Application.Effects;
using Fleans.Application.ExternalTasks;
using Fleans.Application.Logging;
using Fleans.Application.Observability;
using Fleans.Application.Abstractions.Events;
using Fleans.Application.Placement;
using Fleans.Application.Projections;
using Fleans.Application.QueryModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Orleans;
using Orleans.EventSourcing;
using Orleans.EventSourcing.CustomStorage;
using Orleans.Runtime;
using Orleans.Streams;
using System.Collections.Concurrent;
using System.Dynamic;

namespace Fleans.Application.Grains;

// WorkflowInstance is a thin coordinator grain split into 3 partial files.
// Place new methods in the correct file:
//   * WorkflowInstance.cs               — fields, constructor, lifecycle overrides (OnActivateAsync,
//                                         OnDeactivateAsync, TransitionState), ICustomStorageInterface
//                                         (ReadStateFromStorage, ApplyUpdatesToStorage), and all public
//                                         entry points: workflow lifecycle (StartWorkflow);
//                                         activity completion/failure (CompleteActivity, FailActivity);
//                                         child-workflow coordination
//                                         (OnChildWorkflowCompleted,
//                                         OnChildWorkflowFailed); external events (HandleTimerFired,
//                                         HandleMessageDelivery, HandleBoundaryMessageFired,
//                                         HandleSignalDelivery, HandleBoundarySignalFired); user tasks
//                                         (ClaimUserTask, UnclaimUserTask, CompleteUserTask); state
//                                         queries (GetState, GetVariable, GetVariables,
//                                         GetActiveActivities, GetCompletedActivities,
//                                         GetConditionSequenceStates,
//                                         FindForkByToken); request-context / scope utilities.
//   * WorkflowInstance.Infrastructure.cs — private infrastructure (RunExecutionLoop,
//                                         ResolveExternalCompletions, ComputeTransitionsForEntries,
//                                         HandleScopeCompletions, PerformEffects, PerformMessageSubscribe,
//                                         PerformSignalSubscribe, PerformStartChildWorkflow,
//                                         PublishDomainEvent, ProcessPendingEvents, in-process
//                                         condition evaluation (EvaluateNextCondition), script
//                                         dispatch and its result timeout (DispatchQueuedScripts,
//                                         CheckDispatchedScripts, RedispatchExecutingScripts),
//                                         ProcessPendingEventsTimer, DisposePendingEventsTimerIfTerminal,
//                                         DeactivateIfTerminal,
//                                         EnsurePendingEventsTimerRegistered, DrainAndRaiseEvents,
//                                         LogEvent).
//   * WorkflowInstance.Logging.cs       — all [LoggerMessage] partial method declarations.
[CorePlacement]
public partial class WorkflowInstance :
    JournaledGrain<WorkflowInstanceState, WorkflowEvent>,
    IWorkflowInstanceGrain,
    ICustomStorageInterface<WorkflowInstanceState, WorkflowEvent>
{
    public ValueTask<Guid> GetWorkflowInstanceId() => ValueTask.FromResult(this.GetPrimaryKey());
    public ValueTask<string?> GetBusinessId() => ValueTask.FromResult(State.BusinessId);
    private IWorkflowDefinition? _workflowDefinition;
    private WorkflowExecution? _execution;

    private readonly IGrainFactory _grainFactory;
    private readonly WorkflowDefinitionCache _definitions;
    private readonly ILogger<WorkflowInstance> _logger;
    private readonly IEventStore _eventStore;
    private readonly IWorkflowStateProjection _projection;
    private readonly EffectDispatcher _effectDispatcher;
    private readonly int _maxVariablesSizeBytes;
    private readonly WorkerEvaluatorOptions _evaluatorOptions;
    private readonly IConditionExpressionEvaluator _conditionEvaluator;
    private readonly IMappingExpressionEvaluator _mappingEvaluator;

    /// <summary>
    /// Condition evaluations (gateway flows, complex-gateway activation, multi-instance completion)
    /// that this turn's effects asked for. <see cref="RunExecutionLoop"/> evaluates them in this
    /// grain once no activity is pending — no stream, no grain call.
    /// </summary>
    private readonly Queue<IDomainEvent> _pendingConditionEvaluations = new();

    /// <summary>Script tasks started in this turn; dispatched once the turn's events are journaled.</summary>
    private readonly List<ExecuteScriptEvent> _scriptsToDispatch = [];

    /// <summary>Dispatched scripts awaiting their result, by activity instance id (in memory only).</summary>
    private readonly Dictionary<Guid, ScriptDispatch> _dispatchedScripts = [];
    private IGrainTimer? _scriptResultTimer;

    private readonly ConcurrentQueue<(PendingExternalEvent Event, TaskCompletionSource Completion)> _pendingExternalEvents = new();
    private IGrainTimer? _pendingEventsTimer;

    /// <summary>
    /// Serializes durable enqueue writes (RaiseEvent + ConfirmEvents) from the [AlwaysInterleave]
    /// enqueue methods, which can otherwise overlap. Each enqueue persists a PendingEventEnqueued
    /// event so the queue survives forced deactivation (#657).
    /// </summary>
    private readonly SemaphoreSlim _enqueueLock = new(1, 1);

    /// <summary>
    /// Maps op-key → in-flight completion task for enqueued-but-not-yet-drained operations,
    /// so a concurrent retry with the same op-key awaits the original rather than double-enqueueing.
    /// Void ops store a <see cref="Task"/>; the escalation op stores a <see cref="Task{T}"/> of
    /// <see cref="EscalationHandledResult"/>. Cleared when the operation drains.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task> _inFlightOperations = new();

    /// <summary>Activation finished loading State; a later <see cref="ReadStateFromStorage"/> is a re-read.</summary>
    private bool _activated;

    /// <summary>
    /// A re-read after a failed or conflicting append found the journal ahead of this activation,
    /// and Orleans replaced <c>State</c> with that journal's state while the aggregate still holds
    /// the old object (#845). The activation rejects new calls until it deactivates; the next one
    /// replays the journal.
    /// </summary>
    private bool _stateReloaded;

    /// <summary>The running drain is a <see cref="DrainSettledEvents"/>: its snapshot may prune finished history.</summary>
    private bool _drainIsSettled;

    /// <summary>The version the stored snapshot covers; a new one is due every <see cref="IEventStore.SnapshotInterval"/> events.</summary>
    private int _snapshotVersion;

    /// <summary>The number of events in the journal, as of the last read or append.</summary>
    private int _journalVersion;

    /// <summary>The silo's sender of public lifecycle events (#1166), fed from <c>DrainAndRaiseEvents</c>.</summary>
    private readonly LifecycleEventFanout _lifecycleEvents;

    /// <summary>
    /// The tries of the append Orleans is retrying, in order from <see cref="_unconfirmedFromVersion"/>
    /// (#877): each one's first event, its length, and the batch id it was stored with. A failed try
    /// may have been stored after all, so a retry resends it with the same id and the store confirms
    /// it instead of appending it twice. Cleared once the append succeeds or conflicts.
    /// </summary>
    private readonly List<(WorkflowEvent First, int Count, Guid BatchId)> _unconfirmedBatches = [];

    /// <summary>The version the first of <see cref="_unconfirmedBatches"/> was tried at.</summary>
    private int _unconfirmedFromVersion;

    /// <summary>
    /// The read-model row as this activation last asked the projector for (or read on activation);
    /// <c>null</c> when unknown. An append publishes <see cref="InstanceAdvanced"/> only when the
    /// state's row differs from it (#878, #861).
    /// </summary>
    private WorkflowInstanceRow? _publishedRow;

    private IAsyncStream<InstanceAdvanced>? _instanceAdvancedStream;

    /// <summary>Picks this instance's projector bucket (<see cref="ProjectorOptions.BucketFor"/>, #1011).</summary>
    private readonly ProjectorOptions _projectorOptions;
    private readonly ExternalTaskOptions _externalTaskOptions;

    /// <summary>
    /// Custom tasks this activation published, by the dispatch id each was claimed for in the same
    /// journal batch (#818), and whether a delivery has taken that claim. In memory only: a task
    /// published by an earlier activation is claimed under a new dispatch id.
    /// </summary>
    private readonly Dictionary<Guid, bool> _customTaskReservations = new();

    /// <summary>The instance is terminal and asked to be deactivated once idle (#860).</summary>
    private bool _terminalDeactivationRequested;

    private IGrainTimer? _projectionRetryTimer;
    private int _projectionRetryAttempt;
    private static readonly TimeSpan StorageRetryFirstDelay = TimeSpan.FromSeconds(2);
    private const int StorageRetryLimit = 8; // 2 s doubling: gives up after ~8.5 minutes

    private IGrainTimer? _snapshotRetryTimer;
    private int _snapshotRetryAttempt;

    /// <summary>
    /// A call-activity child's start is journaled but not run yet (#838): the root-scope entry
    /// effects it still has to perform, and the zero-delay timer that runs it.
    /// </summary>
    private IReadOnlyList<IInfrastructureEffect>? _deferredStartEffects;
    private IGrainTimer? _deferredStartTimer;

    /// <summary>The main turn has applied events to State that are not drained into the journal yet.</summary>
    private bool HasUndrainedEvents => _execution is not null && _execution.GetUncommittedEvents().Count > 0;

    /// <summary>
    /// An <c>EnqueueDurable</c> (serialized by <see cref="_enqueueLock"/>) is running: it changes
    /// <c>State.PendingOperations</c> before its event is appended. The read model does not
    /// project that collection, but a snapshot taken meanwhile would be ahead of its version.
    /// </summary>
    private bool EnqueueInFlight => _enqueueLock.CurrentCount == 0;

    public WorkflowInstance(
        IGrainFactory grainFactory,
        WorkflowDefinitionCache definitions,
        ILogger<WorkflowInstance> logger,
        IEventStore eventStore,
        IWorkflowStateProjection projection,
        EffectDispatcher effectDispatcher,
        IOptions<WorkflowVariablesOptions> variablesOptions,
        IOptions<WorkerEvaluatorOptions> evaluatorOptions,
        IOptions<ProjectorOptions> projectorOptions,
        IOptions<ExternalTaskOptions> externalTaskOptions,
        IConditionExpressionEvaluator conditionEvaluator,
        IMappingExpressionEvaluator mappingEvaluator,
        LifecycleEventFanout lifecycleEvents)
    {
        _lifecycleEvents = lifecycleEvents;
        _evaluatorOptions = evaluatorOptions.Value;
        _conditionEvaluator = conditionEvaluator;
        _mappingEvaluator = mappingEvaluator;
        _grainFactory = grainFactory;
        _definitions = definitions;
        _logger = logger;
        _eventStore = eventStore;
        _projection = projection;
        _effectDispatcher = effectDispatcher;
        _maxVariablesSizeBytes = variablesOptions.Value.MaxSizeBytes;
        _projectorOptions = projectorOptions.Value;
        _externalTaskOptions = externalTaskOptions.Value;
    }

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        // Loads State through ReadStateFromStorage, which replays the journal itself.
        await base.OnActivateAsync(cancellationToken);
        _activated = true;

        // A snapshot that failed in an earlier activation (its retry gave up, or the silo stopped)
        // has nothing else to write it: a completed or waiting instance appends no more (#861).
        // State is exactly the journal at _journalVersion here.
        if (!_stateReloaded && _journalVersion - _snapshotVersion >= _eventStore.SnapshotInterval
            && !await TryWriteSnapshot(_journalVersion, isRetry: false))
            ScheduleSnapshotRetry();

        RebuildPendingExternalEvents();
        await RedispatchExecutingScripts();
    }

    /// <summary>
    /// After journal replay, rebuild the in-memory pending-events queue from State.PendingOperations
    /// with fresh TaskCompletionSources (the originals were lost on deactivation). On retry the caller
    /// re-calls and hits the AppliedOperations short-circuit; here we just re-process the durable queue
    /// so no enqueued event is lost. (#657)
    /// </summary>
    private void RebuildPendingExternalEvents()
    {
        if (State.PendingOperations.Count == 0)
            return;

        foreach (var (opKey, payload) in State.PendingOperations)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingExternalEvent inMemory = payload switch
            {
                Fleans.Domain.Events.PendingChildCompletedPayload p =>
                    new PendingChildCompleted(p.ChildWorkflowInstanceId, p.ParentActivityId, p.ChildVariables) { OperationId = opKey },
                Fleans.Domain.Events.PendingChildFailedPayload p =>
                    new PendingChildFailed(p.ChildWorkflowInstanceId, p.ParentActivityId, new Exception(p.ExceptionMessage)) { OperationId = opKey },
                Fleans.Domain.Events.PendingSignalDeliveryPayload p =>
                    new PendingSignalDelivery(p.ActivityId, p.HostActivityInstanceId) { OperationId = opKey },
                Fleans.Domain.Events.PendingBoundarySignalFiredPayload p =>
                    new PendingBoundarySignalFired(p.BoundaryActivityId, p.HostActivityInstanceId) { OperationId = opKey },
                Fleans.Domain.Events.PendingChildEscalationRaisedPayload p =>
                    new PendingChildEscalationRaised(
                        p.ChildWorkflowInstanceId, p.HostActivityId, p.EscalationCode, p.Variables,
                        new TaskCompletionSource<EscalationHandledResult>(TaskCreationOptions.RunContinuationsAsynchronously))
                    { OperationId = opKey, EscalationInstanceId = p.EscalationInstanceId },
                _ => throw new InvalidOperationException($"Unknown pending payload type: {payload.GetType().Name}")
            };

            _inFlightOperations[opKey] = inMemory is PendingChildEscalationRaised esc
                ? esc.Tcs.Task
                : tcs.Task;
            _pendingExternalEvents.Enqueue((inMemory, tcs));
        }

        EnsurePendingEventsTimerRegistered();
    }

    // ── JournaledGrain: TransitionState ─────────────────────────────────

    /// <summary>
    /// Always a no-op. <c>State</c> is the adaptor's confirmed view, which the aggregate mutates
    /// before every <c>RaiseEvent</c>, and <see cref="ReadStateFromStorage"/> replays the journal
    /// itself — so there is nothing left to apply. Orleans calls this after each append with the
    /// events just written; applying them would apply them twice (#846).
    /// </summary>
    protected override void TransitionState(
        WorkflowInstanceState state, WorkflowEvent @event)
    {
    }

    // ── ICustomStorageInterface ─────────────────────────────────────────

    public async Task<KeyValuePair<int, WorkflowInstanceState>> ReadStateFromStorage()
    {
        var instanceId = this.GetPrimaryKey();
        if (_activated && !_stateReloaded)
        {
            // Orleans re-reads after a failed or conflicting append, swaps State for the object
            // returned here, then retries the batch on it (#845). The live State already holds the
            // batch (the aggregate applies before RaiseEvent): if nothing was stored past what this
            // activation knows, it is exactly the journal plus that retried batch — keep it.
            var stored = await _eventStore.ReadEventsAsync(instanceId, _journalVersion);
            if (stored.Count == 0)
            {
                LogAppendRetryKeepsState(_journalVersion);
                return new(_journalVersion, State);
            }

            // The failed try may have been stored after all (the error came after the commit). The
            // retry, at this same version, resends it with its batch id and the store confirms it
            // rather than appending it twice (#877). If the batch there is another writer's, that
            // retry conflicts, the tries are dropped, and the next re-read takes the path below.
            if (_unconfirmedBatches.Count > 0)
            {
                LogAppendRetryByBatchId(_journalVersion, _journalVersion + stored.Count);
                return new(_journalVersion, State);
            }

            // The journal moved on without this activation (another writer): State becomes the
            // journal's, the aggregate is out of date.
            _stateReloaded = true;
            LogStateReloaded(_journalVersion, _journalVersion + stored.Count);
            DeactivateOnIdle();
        }

        var grainId = instanceId.ToString();
        // Independent of the state reads below, so it runs alongside them.
        var projectedRowTask = ReadProjectedRow(grainId);

        // The journal is the source of truth; the snapshot only shortens replay. A failed read
        // propagates: Orleans' CustomStorage adaptor retries ReadStateFromStorage with backoff,
        // so the activation waits rather than degrading to a full replay.
        var (state, version, snapshotVersion) = await JournalReplay.LoadAsync(_eventStore, instanceId);
        _snapshotVersion = snapshotVersion;
        _journalVersion = version;

        // Safety net: the stored row differs from the journal's state when a notification was lost
        // (the silo stopped between the append and the publish, the retries gave up, or the
        // projector dropped it) — or is simply still on its way. Unknown (read failed) counts as
        // different. Asking the projector again is harmless: it projects only past what it wrote.
        var (rowRead, projectedRow) = await projectedRowTask;
        _publishedRow = projectedRow;
        if (version > 0 && (!rowRead || projectedRow != WorkflowInstanceRow.From(state)))
        {
            LogProjectionBehind(version);
            if (!await TryPublishAdvanced(state, version))
                ScheduleProjectionRetry();
        }

        return new(version, state);
    }

    private async Task<(bool Read, WorkflowInstanceRow? Row)> ReadProjectedRow(string grainId)
    {
        try
        {
            return (true, await _projection.ReadRowAsync(grainId));
        }
        catch (Exception ex)
        {
            LogProjectionRowReadFailed(ex);
            return (false, null);
        }
    }

    /// <summary>
    /// The grain's only way to the read model: it never writes it, it tells the projector
    /// (<see cref="Projections.WorkflowInstanceProjector"/>) that the journal reached
    /// <paramref name="version"/>, on the stream of the instance's bucket. Publishes only when <paramref name="state"/>'s row differs from
    /// <see cref="_publishedRow"/> — a running instance projects only its row, which changes on a
    /// handful of events, not on every append. A completed instance always publishes: its details
    /// are projected too, and appends after completion are rare. Two interleaved calls may both
    /// publish; the projector coalesces them. Failures are logged and reported, never thrown.
    /// </summary>
    private async Task<bool> TryPublishAdvanced(WorkflowInstanceState state, int version)
    {
        var row = WorkflowInstanceRow.From(state);
        if (row == _publishedRow && !state.IsCompleted)
            return true;
        try
        {
            _instanceAdvancedStream ??= this.GetStreamProvider(WorkflowEventStreams.StreamProvider)
                .GetStream<InstanceAdvanced>(StreamId.Create(
                    WorkflowEventStreams.InstanceAdvancedStreamNamespace,
                    WorkflowEventStreams.InstanceAdvancedStreamKey(_projectorOptions.BucketFor(this.GetPrimaryKey()))));
            await _instanceAdvancedStream.OnNextAsync(new InstanceAdvanced(this.GetPrimaryKey(), version, DateTimeOffset.UtcNow));
            _publishedRow = row;
            return true;
        }
        catch (Exception ex)
        {
            LogProjectionWriteFailed(version, ex);
            return false;
        }
    }

    /// <summary>
    /// A failed publish must not wait for the next append — the failed one may be the instance's
    /// last (e.g. WorkflowCompleted). A keep-alive timer republishes with doubling delays; after
    /// <see cref="StorageRetryLimit"/> attempts it gives up (Error 1135) and lets the grain
    /// deactivate, leaving the catch-up to the next activation instead of pinning the grain.
    /// </summary>
    private void ScheduleProjectionRetry()
    {
        if (_projectionRetryTimer is not null)
            return;
        _projectionRetryAttempt = 0;
        _projectionRetryTimer = this.RegisterGrainTimer(RetryProjection,
            new GrainTimerCreationOptions(StorageRetryFirstDelay, Timeout.InfiniteTimeSpan) { KeepAlive = true });
    }

    private async Task RetryProjection(CancellationToken cancellationToken)
    {
        // After a re-read State lags _journalVersion; the next activation catches the read model up.
        if (_stateReloaded)
        {
            StopProjectionRetry();
            return;
        }

        // State ahead of the journal: the drain's own projection write follows and settles the retry.
        if (!HasUndrainedEvents)
        {
            var version = _journalVersion;
            if (await TryPublishAdvanced(State, version))
            {
                LogProjectionCaughtUp(version);
                StopProjectionRetry();
                DeactivateIfTerminal();
                return;
            }

            if (++_projectionRetryAttempt >= StorageRetryLimit)
            {
                LogProjectionRetryGaveUp(version, _projectionRetryAttempt);
                StopProjectionRetry();
                return;
            }
        }

        _projectionRetryTimer?.Change(StorageRetryFirstDelay * (1 << _projectionRetryAttempt), Timeout.InfiniteTimeSpan);
    }

    private void StopProjectionRetry()
    {
        _projectionRetryTimer?.Dispose();
        _projectionRetryTimer = null;
    }

    /// <summary>
    /// A failed snapshot write must not wait for the next interval's append — the failed one may
    /// be followed by none (the instance completed or waits), and the tail past the last snapshot
    /// decides whether the next activation fits in <c>Persistence:MaxEventsPerLoad</c> (#861).
    /// Same doubling keep-alive timer as <see cref="ScheduleProjectionRetry"/>.
    /// </summary>
    private void ScheduleSnapshotRetry()
    {
        if (_snapshotRetryTimer is not null)
            return;
        _snapshotRetryAttempt = 0;
        _snapshotRetryTimer = this.RegisterGrainTimer(RetrySnapshot,
            new GrainTimerCreationOptions(StorageRetryFirstDelay, Timeout.InfiniteTimeSpan) { KeepAlive = true });
    }

    private async Task RetrySnapshot(CancellationToken cancellationToken)
    {
        // After a re-read State lags _journalVersion; a snapshot of it would be wrong. A later
        // append's own snapshot settles the retry too.
        if (_stateReloaded || _snapshotVersion >= _journalVersion)
        {
            EndSnapshotRetry();
            return;
        }

        // Same guard as the append's snapshot: State must be exactly the journal at _journalVersion.
        // A blocked tick counts as an attempt, so the keep-alive timer ends within the limit.
        if (!HasUndrainedEvents && !EnqueueInFlight && await TryWriteSnapshot(_journalVersion, isRetry: true))
        {
            LogSnapshotCaughtUp(_snapshotVersion);
            EndSnapshotRetry();
            return;
        }

        if (++_snapshotRetryAttempt >= StorageRetryLimit)
        {
            LogSnapshotRetryGaveUp(_journalVersion, _snapshotRetryAttempt);
            EndSnapshotRetry();
            return;
        }

        _snapshotRetryTimer?.Change(StorageRetryFirstDelay * (1 << _snapshotRetryAttempt), Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Writes <c>State</c> as the snapshot at <paramref name="version"/>; the caller guarantees that
    /// is exactly the journal's state there. Serializes before its first await, so no interleaving
    /// call changes State in between. Failures are logged, never thrown: 1131 (Error) on a first
    /// failure, 1145 (Warning) on a retry's.
    /// </summary>
    private async Task<bool> TryWriteSnapshot(int version, bool isRetry)
    {
        try
        {
            await _eventStore.WriteSnapshotAsync(this.GetPrimaryKey(), version, State);
            // An interleaved write may have stored a newer one meanwhile; the store keeps the newer too.
            _snapshotVersion = Math.Max(_snapshotVersion, version);
            return true;
        }
        catch (Exception ex)
        {
            // The first failure is an Error, not a Warning: once the tail passes
            // Persistence:MaxEventsPerLoad, the instance can no longer activate. Its retries warn,
            // so one outage is one Error per instance (and 1144 if they give up).
            if (isRetry)
                LogSnapshotRetryFailed(version, version - _snapshotVersion, ex);
            else
                LogSnapshotWriteFailed(version, version - _snapshotVersion, ex);
            return false;
        }
    }

    /// <summary>The retry ended, either way: a terminal instance may now deactivate (#860).</summary>
    private void EndSnapshotRetry()
    {
        StopSnapshotRetry();
        DeactivateIfTerminal();
    }

    private void StopSnapshotRetry()
    {
        _snapshotRetryTimer?.Dispose();
        _snapshotRetryTimer = null;
    }

    public async Task<bool> ApplyUpdatesToStorage(
        IReadOnlyList<WorkflowEvent> updates, int expectedVersion)
    {
        var instanceId = this.GetPrimaryKey();
        // expectedVersion is the confirmed event count BEFORE these updates.
        if (!await TimedAppend(instanceId, updates, expectedVersion))
            return false;

        // The append is the commit. Everything below derives from the journal and must not
        // throw: Orleans would retry a batch that is already stored and append it twice.
        var version = expectedVersion + updates.Count;
        _journalVersion = version;

        // A durable enqueue can confirm while the main turn has applied events to State but not
        // drained them; State then holds mutations the journal lacks. Skip — the drain's own
        // append publishes and snapshots.
        if (HasUndrainedEvents)
            return true;

        // After a re-read, State lacks this batch (the adaptor applies nothing; see
        // TransitionState). The next activation replays it and catches the read model up.
        if (_stateReloaded)
            return true;

        // The read model is projected asynchronously from the journal (#861): only a notification
        // leaves the grain here.
        if (await TryPublishAdvanced(State, version))
            StopProjectionRetry();
        else
            ScheduleProjectionRetry();

        // A snapshot must be the state at `version`, less pruned history. Log writes run one at a
        // time, so an enqueue that changed State during the awaits above is still in flight here —
        // skip, a later append writes it. No await separates this check from WriteSnapshotAsync's
        // (synchronous) serialization.
        var lag = version - _snapshotVersion;
        if (!EnqueueInFlight && lag >= _eventStore.SnapshotInterval)
        {
            PruneFinishedHistory(version);
            if (await TryWriteSnapshot(version, isRetry: _snapshotRetryTimer is not null))
                StopSnapshotRetry();
            else
                ScheduleSnapshotRetry();
        }

        return true;
    }

    /// <summary>
    /// Takes the finished history the engine no longer needs out of State, just before a snapshot
    /// (#1050). The flag it sets on State makes details reads go to the journal from now on, so a
    /// snapshot write that then fails loses nothing: the journal still holds everything, and an
    /// activation from the older snapshot rebuilds the history it pruned here.
    /// </summary>
    private void PruneFinishedHistory(int version)
    {
        if (!_drainIsSettled)
            return;

        var (entries, conditionResults) = _execution!.PruneFinishedHistory();
        if (entries > 0 || conditionResults > 0)
            LogFinishedHistoryPruned(version, entries, conditionResults);
    }

    /// <summary>
    /// Every journal append goes through here (the drain's and the durable enqueue's
    /// <c>ConfirmEvents</c> both end in <see cref="ApplyUpdatesToStorage"/>), so this is the one
    /// place <c>fleans.journal.append.duration</c> is recorded — including a try that throws.
    /// </summary>
    private async Task<bool> TimedAppend(Guid instanceId, IReadOnlyList<WorkflowEvent> updates, int expectedVersion)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = "failed";
        try
        {
            var appended = await AppendIdempotently(instanceId, updates, expectedVersion);
            result = appended ? "appended" : "conflict";
            return appended;
        }
        finally
        {
            FleansDiagnostics.RecordJournalAppend(System.Diagnostics.Stopwatch.GetElapsedTime(started), result);
        }
    }

    /// <summary>
    /// Appends Orleans' batch so that a retry never stores an event twice (#877). Orleans retries a
    /// failed append with every pending event — the failed try's own event objects, followed by any
    /// raised since — at the version <see cref="ReadStateFromStorage"/> returned, which stays at the
    /// failed try's version. Each earlier try is resent as it was, with its batch id, so the store
    /// confirms one that was stored after all; the events past them form a new batch with a new id.
    /// </summary>
    private async Task<bool> AppendIdempotently(Guid instanceId, IReadOnlyList<WorkflowEvent> updates, int expectedVersion)
    {
        if (!IsRetryOfUnconfirmedBatches(updates, expectedVersion))
            _unconfirmedBatches.Clear();
        _unconfirmedFromVersion = expectedVersion;

        var tried = _unconfirmedBatches.Sum(b => b.Count);
        if (tried < updates.Count)
            _unconfirmedBatches.Add((updates[tried], updates.Count - tried, Guid.NewGuid()));

        var offset = 0;
        foreach (var batch in _unconfirmedBatches)
        {
            var events = batch.Count == updates.Count ? updates : updates.Skip(offset).Take(batch.Count).ToList();
            // A throw keeps the tries for the retry: any of them may have been stored.
            if (!await _eventStore.AppendEventsAsync(instanceId, events, expectedVersion + offset, batch.BatchId))
            {
                // Another writer's batch is there. Orleans re-reads, and the activation retires.
                _unconfirmedBatches.Clear();
                return false;
            }
            offset += batch.Count;
        }

        _unconfirmedBatches.Clear();
        return true;
    }

    /// <summary>
    /// <paramref name="updates"/> starts with the unconfirmed tries, in order, at their version. Always
    /// true for an Orleans retry: its pending queue only grows at the end until a write succeeds.
    /// </summary>
    private bool IsRetryOfUnconfirmedBatches(IReadOnlyList<WorkflowEvent> updates, int expectedVersion)
    {
        if (_unconfirmedBatches.Count == 0 || expectedVersion != _unconfirmedFromVersion)
            return false;
        var offset = 0;
        foreach (var batch in _unconfirmedBatches)
        {
            if (offset + batch.Count > updates.Count || !ReferenceEquals(updates[offset], batch.First))
                return false;
            offset += batch.Count;
        }
        return true;
    }

    private async ValueTask EnsureExecution()
    {
        ThrowIfStateReloaded();
        await EnsureWorkflowDefinitionAsync();
        _execution ??= new WorkflowExecution(State, _workflowDefinition!, _mappingEvaluator);
        await RunDeferredStartIfPending();
    }

    /// <summary>
    /// The one start path (#863): creates and starts the instance in a single call and a single
    /// journal append — <c>WorkflowStarted</c>, the start activity, the parent link, the input
    /// variables and <c>ExecutionStarted</c> — then runs it until it waits. A retried start of an
    /// instance already started from the same process definition is a no-op (1147), so a caller
    /// that lost the reply can call again.
    /// </summary>
    public async Task StartWorkflow(
        IWorkflowDefinition workflow,
        string? startActivityId = null,
        string? businessId = null,
        ExpandoObject? variables = null,
        ParentInfo? parent = null)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        ThrowIfStateReloaded();
        if (State.IsStarted)
        {
            if (State.ProcessDefinitionId != workflow.ProcessDefinitionId)
                throw new InvalidOperationException(
                    $"Workflow instance '{this.GetPrimaryKey()}' is already started from '{State.ProcessDefinitionId}'.");
            LogDuplicateStartIgnored(workflow.ProcessDefinitionId);
            return;
        }
        EnsureVariablesWithinLimit(variables);

        // CreateAndStart validates (business id, start activity) before emitting anything. Assign
        // the fields only after it succeeds, so a rejected start leaves the grain unset and a retry
        // with valid input works.
        var execution = new WorkflowExecution(State, workflow, _mappingEvaluator);
        var scopeEntryEffects = execution.CreateAndStart(this.GetPrimaryKey(), startActivityId, businessId, variables, parent);
        _workflowDefinition = workflow;
        _execution = execution;

        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogWorkflowStarted();

        if (parent is not null)
        {
            // A call-activity child (#838): journal the start and run it in a turn of its own. The
            // parent is inside its turn awaiting this call, so a child that completes, fails or
            // escalates before its first wait state would call back into a parent that cannot
            // process the callback until this call returns — both sides would wait for the
            // response timeout.
            await DrainSettledEvents();
            _deferredStartEffects = scopeEntryEffects;
            _deferredStartTimer = this.RegisterGrainTimer(
                RunDeferredStartTimer,
                state: new object(),
                options: new GrainTimerCreationOptions
                {
                    DueTime = TimeSpan.Zero,
                    Period = Timeout.InfiniteTimeSpan,
                    Interleave = false
                });
            LogChildStartDeferred(parent.InstanceId, parent.ActivityId);
            return;
        }

        await RunStartedExecution(scopeEntryEffects);
    }

    /// <summary>
    /// Runs a just-started instance until it waits: arms the root-scope listeners, runs the
    /// execution loop and drains what the run queued.
    /// </summary>
    private async Task RunStartedExecution(IReadOnlyList<IInfrastructureEffect> scopeEntryEffects)
    {
        // Root-scope entry effects: event sub-process timer/message listener registrations.
        if (scopeEntryEffects.Count > 0)
        {
            LogRootScopeListenersArmed(scopeEntryEffects.Count);
            await PerformEffects(scopeEntryEffects);
        }

        await RunExecutionLoop();
        await ProcessPendingEvents();
    }

    private Task RunDeferredStartTimer(object state, CancellationToken cancellationToken) =>
        RunDeferredStartIfPending();

    /// <summary>
    /// Runs a call-activity child's deferred start (#838) once: from its zero-delay timer, or from
    /// the next call that changes the instance if that call arrives first, so the call sees the
    /// child already running. A run that throws reports the child as failed to the parent, as the
    /// failed start call did before.
    /// </summary>
    private async Task RunDeferredStartIfPending()
    {
        if (_deferredStartEffects is not { } effects)
            return;
        _deferredStartEffects = null;
        _deferredStartTimer?.Dispose();
        _deferredStartTimer = null;

        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogChildStartRunning();
        try
        {
            await RunStartedExecution(effects);
        }
        catch (Exception ex) when (ex is not WorkflowInstanceStaleException
            && State.ParentWorkflowInstanceId is { } parentId && !State.IsCompleted)
        {
            LogChildStartRunFailed(ex);
            await PerformEffects([new NotifyParentFailedEffect(parentId, State.ParentActivityId!, ex)]);
        }
    }

    private async ValueTask<IWorkflowDefinition> GetWorkflowDefinition()
    {
        await EnsureWorkflowDefinitionAsync();
        return _workflowDefinition!;
    }

    private async ValueTask EnsureWorkflowDefinitionAsync()
    {
        if (_workflowDefinition is not null)
            return;

        // No ProcessDefinitionId ⇒ SetWorkflow never ran ⇒ this grain id is not a workflow
        // instance. KeyNotFoundException maps to 404 at the API (GlobalExceptionHandler);
        // the previous InvalidOperationException surfaced as a 409 with an internal message.
        var processDefId = State.ProcessDefinitionId
            ?? throw new KeyNotFoundException($"Workflow instance '{this.GetPrimaryKey()}' not found.");

        // The silo's shared copy: no grain call and no copy per activation (#860).
        _workflowDefinition = await _definitions.GetAsync(processDefId);
    }

    /// <summary>
    /// Rejects a variables document larger than <see cref="WorkflowVariablesOptions.MaxSizeBytes"/>
    /// (measured as JSON) before the operation applies anything. Called first by every entry point
    /// that takes variables from outside the engine.
    /// </summary>
    private void EnsureVariablesWithinLimit(ExpandoObject? variables)
    {
        if (IsWithinVariablesLimit(variables, out var size))
            return;

        throw new ArgumentException(
            $"Variables are {size} bytes as JSON; the limit is {_maxVariablesSizeBytes} " +
            $"({WorkflowVariablesOptions.SectionName}:MaxSizeBytes).");
    }

    private bool IsWithinVariablesLimit(ExpandoObject? variables, out int size)
    {
        size = variables is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(variables));
        if (size <= _maxVariablesSizeBytes)
            return true;

        LogVariablesTooLarge(size, _maxVariablesSizeBytes);
        return false;
    }

    private void SetWorkflowRequestContext()
    {
        if (_workflowDefinition is null) return;

        WorkflowLoggingContext.SetInstance(
            _workflowDefinition.WorkflowId, _workflowDefinition.ProcessDefinitionId, this.GetPrimaryKey(), State.BusinessId);
    }

    private IDisposable? BeginWorkflowScope()
    {
        if (_workflowDefinition is null) return null;

        return WorkflowLoggingContext.BeginScope(
            _logger, _workflowDefinition.WorkflowId, _workflowDefinition.ProcessDefinitionId, this.GetPrimaryKey(),
            State.BusinessId);
    }

    // ── Activity Lifecycle ──────────────────────────────────────────────

    public async Task CompleteActivity(string activityId, ExpandoObject variables)
    {
        EnsureVariablesWithinLimit(variables);
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogCompletingActivity(activityId);

        var effects = _execution!.CompleteActivity(activityId, null, variables);
        await PerformEffects(effects);
        await ResolveExternalCompletions();
        await RunExecutionLoop();
        await ProcessPendingEvents();
    }

    public async Task CompleteActivity(string activityId, Guid activityInstanceId, ExpandoObject variables)
    {
        EnsureVariablesWithinLimit(variables);
        await EnsureExecution();

        // Stale callback guard
        if (!State.HasActiveEntry(activityInstanceId))
        {
            LogStaleCallbackIgnored(activityId, activityInstanceId, "CompleteActivity");
            return;
        }

        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogCompletingActivity(activityId);

        var effects = _execution!.CompleteActivity(activityId, activityInstanceId, variables);
        await PerformEffects(effects);
        await ResolveExternalCompletions();
        await RunExecutionLoop();
        await ProcessPendingEvents();
    }

    public async Task FailActivity(string activityId, Exception exception)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogFailingActivity(activityId);

        var effects = _execution!.FailActivity(activityId, null, exception);
        await PerformEffects(effects);
        await ResolveExternalCompletions();
        await RunExecutionLoop();
        await ProcessPendingEvents();
    }

    public Task FailActivity(string activityId, Guid activityInstanceId, Exception exception) =>
        FailActivity(activityId, activityInstanceId, exception, variables: null);

    public async Task FailActivity(string activityId, Guid activityInstanceId, Exception exception, ExpandoObject? variables)
    {
        // The failure must land even when its variables are too large — rejecting it would leave
        // the activity running forever — so oversized failure variables are dropped (1140).
        if (!IsWithinVariablesLimit(variables, out _))
            variables = null;
        await EnsureExecution();

        // Stale callback guard
        if (!State.HasActiveEntry(activityInstanceId))
        {
            LogStaleCallbackIgnored(activityId, activityInstanceId, "FailActivity");
            return;
        }

        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogFailingActivity(activityId);

        var effects = _execution!.FailActivity(activityId, activityInstanceId, exception, variables);
        await PerformEffects(effects);
        await ResolveExternalCompletions();
        await RunExecutionLoop();
        await ProcessPendingEvents();
    }

    /// <summary>
    /// Applies a complex gateway's activation-condition result: a late or false result changes
    /// nothing (guard 3 — the join fires once), a true one fires the join.
    /// </summary>
    private void ApplyActivationConditionResult(string activityId, Guid activityInstanceId, bool result)
    {
        LogCompleteActivationCondition(activityId, activityInstanceId, result);

        var joinState = _execution!.GetComplexGatewayJoinStateFor(activityInstanceId);
        if (joinState is null || joinState.HasFired)
        {
            LogComplexGatewayActivationConditionLateCallback(activityInstanceId);
            return;
        }
        if (!result)
        {
            LogComplexGatewayWaitingForMoreTokens(
                activityInstanceId, joinState.WaitingTokenCount, joinState.ActivationCondition);
            return;
        }
        LogComplexGatewayActivationConditionMet(
            joinState.ActivationCondition, activityInstanceId, joinState.WaitingTokenCount);

        _execution!.FireComplexGatewayJoin(activityInstanceId);
    }

    public async Task OnChildWorkflowCompleted(string operationId, Guid childWorkflowInstanceId, string parentActivityId, ExpandoObject childVariables)
    {
        LogChildWorkflowCompletedQueued(parentActivityId);

        // (a) Already applied → caller is retrying; short-circuit to the persisted (void) outcome.
        if (State.TryGetAppliedOperation(operationId, out _))
        {
            LogPendingOpDeduplicated(operationId);
            return;
        }

        // (b) In-flight → return the existing TCS task (no double-enqueue).
        if (TryGetInFlight(operationId, out var inflight))
        {
            await inflight;
            return;
        }

        // (c) Fresh → durably persist + enqueue.
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await EnqueueDurable(operationId,
            new PendingChildCompletedPayload(parentActivityId, childVariables, childWorkflowInstanceId),
            new PendingChildCompleted(childWorkflowInstanceId, parentActivityId, childVariables) { OperationId = operationId },
            tcs);
        await tcs.Task;
    }

    public async Task OnChildWorkflowFailed(string operationId, Guid childWorkflowInstanceId, string parentActivityId, Exception exception)
    {
        LogChildWorkflowFailedQueued(parentActivityId);

        if (State.TryGetAppliedOperation(operationId, out _))
        {
            LogPendingOpDeduplicated(operationId);
            return;
        }

        if (TryGetInFlight(operationId, out var inflight))
        {
            await inflight;
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await EnqueueDurable(operationId,
            new PendingChildFailedPayload(parentActivityId, exception.Message, childWorkflowInstanceId),
            new PendingChildFailed(childWorkflowInstanceId, parentActivityId, exception) { OperationId = operationId },
            tcs);
        await tcs.Task;
    }

    public async Task<EscalationHandledResult> OnChildEscalationRaised(
        string operationId, Guid escalationInstanceId,
        Guid childWorkflowInstanceId, string hostActivityId,
        string escalationCode, ExpandoObject variables)
    {
        LogChildEscalationRaisedQueued(childWorkflowInstanceId, escalationCode);

        // (a) Already applied → return the persisted EscalationHandledResult without re-processing.
        if (State.TryGetAppliedOperation(operationId, out var applied))
        {
            LogPendingOpDeduplicated(operationId);
            return applied?.EscalationResult ?? EscalationHandledResult.Unhandled;
        }

        // (b) In-flight → await the existing in-memory TCS so the caller observes the same result.
        if (TryGetInFlightEscalation(operationId, out var inflight))
        {
            return await inflight;
        }

        // (c) Fresh → durably persist + enqueue.
        var resultTcs = new TaskCompletionSource<EscalationHandledResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wrapper = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await EnqueueDurable(operationId,
            new PendingChildEscalationRaisedPayload(
                childWorkflowInstanceId, hostActivityId, escalationCode, variables, escalationInstanceId),
            new PendingChildEscalationRaised(
                childWorkflowInstanceId, hostActivityId, escalationCode, variables, resultTcs)
            { OperationId = operationId, EscalationInstanceId = escalationInstanceId },
            wrapper);
        return await resultTcs.Task;
    }

    // ── Instance migration (#1069) ──────────────────────────────────────

    public async Task<InstanceMigrationResult> Migrate(string migrationId, MigrationPlan plan, bool dryRun)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(migrationId);
        ArgumentNullException.ThrowIfNull(plan);
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();

        var instanceId = this.GetPrimaryKey();
        var sourceId = State.ProcessDefinitionId;
        var processKey = _workflowDefinition!.WorkflowId;

        // Idempotent (stream-redelivery guard set, docs/conventions/invariants.md): the same
        // migration id, or the same target and mapping as the last migration, changes nothing.
        if (State.HasMigration(migrationId) || IsLastMigration(plan))
        {
            LogMigrationRepeated(migrationId, plan.TargetProcessDefinitionId);
            if (!dryRun)
                FleansDiagnostics.OnInstanceMigration("already_migrated", processKey);
            return new InstanceMigrationResult(instanceId, InstanceMigrationOutcome.AlreadyMigrated,
                sourceId, plan.TargetProcessDefinitionId, []);
        }

        var target = await _definitions.GetAsync(plan.TargetProcessDefinitionId);

        if (dryRun)
        {
            var problems = _execution!.ValidateMigration(plan, target);
            return new InstanceMigrationResult(instanceId,
                problems.Count == 0 ? InstanceMigrationOutcome.Migratable : InstanceMigrationOutcome.Rejected,
                sourceId, plan.TargetProcessDefinitionId, problems);
        }

        LogMigrationStarted(sourceId, plan.TargetProcessDefinitionId, migrationId, plan.Mappings.Count, plan.UpdateEventTriggers);
        IReadOnlyList<IInfrastructureEffect> effects;
        try
        {
            effects = _execution!.Migrate(plan, target, migrationId);
        }
        catch (InstanceMigrationRejectedException ex)
        {
            LogMigrationRejected(migrationId, plan.TargetProcessDefinitionId,
                string.Join(",", ex.Rejections.Select(r => r.Code).Distinct()));
            FleansDiagnostics.OnInstanceMigration("rejected", processKey);
            return new InstanceMigrationResult(instanceId, InstanceMigrationOutcome.Rejected,
                sourceId, plan.TargetProcessDefinitionId, ex.Rejections.ToList());
        }

        // InstanceMigrated is durable before any subscription changes (persist before external
        // calls); then every later transition — including a failure the effects report — runs on
        // the target definition.
        await DrainAndRaiseEvents();
        _workflowDefinition = target;
        _execution = new WorkflowExecution(State, target, _mappingEvaluator);
        SetWorkflowRequestContext();

        await PerformEffects(effects);
        await ResolveExternalCompletions();
        await RunExecutionLoop();
        await ProcessPendingEvents();

        return new InstanceMigrationResult(instanceId, InstanceMigrationOutcome.Migrated,
            sourceId, plan.TargetProcessDefinitionId, []);
    }

    private bool IsLastMigration(MigrationPlan plan)
        => State.ProcessDefinitionId == plan.TargetProcessDefinitionId
           && State.Migrations.LastOrDefault() is { } last
           && last.TargetProcessDefinitionId == plan.TargetProcessDefinitionId
           && last.Mappings.SequenceEqual(plan.RenamingMappings());

    // ── Event Handling ──────────────────────────────────────────────────

    public async Task<TimeSpan?> HandleTimerFired(string timerActivityId, Guid hostActivityInstanceId, DateTimeOffset? dueAt = null)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogTimerReminderFired(timerActivityId);

        // Pre-call stale guard: catches late fires (post-completion, post-cancel,
        // post-host-scope-completion) before aggregate dispatch. Pairs with
        // TimerCallbackGrain.Cancel's swallow-on-failure cleanup per the
        // registration-vs-cleanup asymmetry rule (CLAUDE.md Design constraints).
        // Mirrors the aggregate's internal guards in HandleTimerFired and
        // TryActivateTimerEventSubProcess — see WorkflowExecution.IsTimerFireStale.
        if (_execution!.IsTimerFireStale(timerActivityId, hostActivityInstanceId))
        {
            LogTimerFiredAfterActivityResolved(timerActivityId, hostActivityInstanceId);
            return null;
        }

        // Every effect dispatched in this turn — including cleanups when a scope or the whole
        // workflow completes as a result — skips unregistering this timer (see FiredTimer).
        _firedTimer = (timerActivityId, hostActivityInstanceId);
        try
        {
            return await RunTimerFired(timerActivityId, hostActivityInstanceId, dueAt);
        }
        finally
        {
            _firedTimer = null;
        }
    }

    private (string TimerActivityId, Guid HostActivityInstanceId)? _firedTimer;

    private async Task<TimeSpan?> RunTimerFired(string timerActivityId, Guid hostActivityInstanceId, DateTimeOffset? dueAt)
    {
        var effects = _execution!.HandleTimerFired(timerActivityId, hostActivityInstanceId, dueAt);

        // Intercept RegisterTimerEffect for cycle re-registration: return the DueTime
        // instead of calling callbackGrain.Activate() — avoids Orleans non-reentrant
        // grain deadlock when TimerCallbackGrain calls back to itself (issue #130).
        TimeSpan? cycleReRegistration = null;
        var filteredEffects = new List<IInfrastructureEffect>();
        foreach (var effect in effects)
        {
            if (effect is RegisterTimerEffect timerEffect
                && timerEffect.TimerActivityId == timerActivityId
                && timerEffect.HostActivityInstanceId == hostActivityInstanceId)
            {
                cycleReRegistration = timerEffect.DueTime;
                LogTimerCycleReRegistrationDeferred(timerActivityId, timerEffect.DueTime);
            }
            else
            {
                filteredEffects.Add(effect);
            }
        }

        await PerformEffects(filteredEffects);
        await ResolveExternalCompletions();
        await RunExecutionLoop();
        await ProcessPendingEvents();

        // A cycle timer whose fire ended the workflow must not be re-armed on the terminal instance.
        return State.IsCompleted ? null : cycleReRegistration;
    }

    public async Task<bool> HandleMessageDelivery(string operationId, string activityId, Guid hostActivityInstanceId, ExpandoObject variables)
    {
        EnsureVariablesWithinLimit(variables);
        // A subscription left behind by an instance that was since purged: nothing to deliver to.
        if (_workflowDefinition is null && State.ProcessDefinitionId is null)
        {
            LogStaleMessageDeliveryIgnored(activityId, hostActivityInstanceId);
            return false;
        }
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();

        // A retry of a delivery whose call failed after it was applied: already consumed. Without
        // this a non-interrupting boundary or event sub-process would fire again (#1155).
        // The failed attempt's re-subscribe was dropped with it, so a listener that stays armed
        // subscribes again.
        if (_execution!.IsMessageDeliveryApplied(operationId, activityId, hostActivityInstanceId))
        {
            LogMessageDeliveryDeduplicated(operationId, activityId, hostActivityInstanceId);
            await PerformEffects(_execution.RearmMessageSubscription(activityId, hostActivityInstanceId));
            await ProcessPendingEvents();
            return true;
        }

        // Consumed = the delivery changed the instance. Every path that acts on a message emits an
        // event; a stale target (finished catch, closed scope, interrupting handler already
        // running) emits none, and the correlation grain then reports the message undelivered (#847).
        var eventCountBefore = _execution.GetUncommittedEvents().Count;
        var effects = _execution.HandleMessageDelivery(operationId, activityId, hostActivityInstanceId, variables);
        var consumed = _execution.GetUncommittedEvents().Count > eventCountBefore;
        if (!consumed)
            LogStaleMessageDeliveryIgnored(activityId, hostActivityInstanceId);
        await PerformEffects(effects);
        await ResolveExternalCompletions();
        await RunExecutionLoop();
        await ProcessPendingEvents();
        return consumed;
    }

    public async Task HandleBoundaryMessageFired(string boundaryActivityId, Guid hostActivityInstanceId)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();

        // HandleMessageDelivery on the aggregate handles both boundary and non-boundary
        var effects = _execution!.HandleMessageDelivery(boundaryActivityId, hostActivityInstanceId, new ExpandoObject());
        await PerformEffects(effects);
        await ResolveExternalCompletions();
        await RunExecutionLoop();
        await ProcessPendingEvents();
    }

    public async Task HandleSignalDelivery(string operationId, string activityId, Guid hostActivityInstanceId)
    {
        LogSignalDeliveryQueued(activityId, hostActivityInstanceId);

        // The bucket fixes the op-id when it takes the subscription; the delivery stream redelivers
        // a call that failed after the instance had queued it (#976), so dedup like the child callbacks.
        if (State.TryGetAppliedOperation(operationId, out _))
        {
            LogPendingOpDeduplicated(operationId);
            return;
        }

        if (TryGetInFlight(operationId, out var inflight))
        {
            await inflight;
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await EnqueueDurable(operationId,
            new PendingSignalDeliveryPayload(activityId, hostActivityInstanceId),
            new PendingSignalDelivery(activityId, hostActivityInstanceId) { OperationId = operationId },
            tcs);
        await tcs.Task;
    }

    public async Task HandleBoundarySignalFired(string boundaryActivityId, Guid hostActivityInstanceId)
    {
        LogBoundarySignalFiredQueued(boundaryActivityId, hostActivityInstanceId);
        var opKey = $"boundary-signal:{Guid.NewGuid()}";
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await EnqueueDurable(opKey,
            new PendingBoundarySignalFiredPayload(boundaryActivityId, hostActivityInstanceId),
            new PendingBoundarySignalFired(boundaryActivityId, hostActivityInstanceId) { OperationId = opKey },
            tcs);
        await tcs.Task;
    }

    // ── Custom-task claims (#818) ────────────────────────────────────────

    public async Task<CustomTaskTake> TakeCustomTask(Guid activityInstanceId, Guid reservation)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();

        // The first delivery of a task this activation published: the reservation's claim is
        // journaled with the publish, so this renews it only when half its lease is gone.
        var dispatchId = _customTaskReservations.TryGetValue(reservation, out var taken) && !taken
            ? reservation
            : Guid.NewGuid();
        var result = _execution!.ClaimCustomTask(activityInstanceId, dispatchId, _externalTaskOptions.WorkerTimeout);
        await ProcessPendingEvents();
        ThrowIfStateReloaded();

        if (result == CustomTaskClaimResult.Granted && dispatchId == reservation)
            _customTaskReservations[reservation] = true;
        else if (result == CustomTaskClaimResult.Finished)
            _customTaskReservations.Remove(reservation);
        return new CustomTaskTake(result, dispatchId);
    }

    public async Task<CustomTaskClaimResult> ClaimCustomTask(Guid activityInstanceId, Guid dispatchId, TimeSpan? lease)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();

        var result = _execution!.ClaimCustomTask(activityInstanceId, dispatchId, lease);
        await ProcessPendingEvents();
        // The append conflicted with another activation's (#845): its claim is journaled behind
        // the other writer's batch, where Apply keeps an earlier claim. This dispatch may not hold
        // the task, so it must not run it; the redelivery asks the next activation.
        ThrowIfStateReloaded();
        return result;
    }

    public async Task ReleaseCustomTaskClaim(Guid activityInstanceId, Guid dispatchId)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();

        _execution!.ReleaseCustomTaskClaim(activityInstanceId, dispatchId);
        await ProcessPendingEvents();
    }

    // ── User Task Lifecycle ──────────────────────────────────────────────

    public async Task ClaimUserTask(Guid activityInstanceId, string userId, IReadOnlyList<string> userGroups)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogUserTaskClaimAttempt(activityInstanceId, userId);

        try
        {
            var effects = _execution!.ClaimUserTask(activityInstanceId, userId, userGroups);
            await PerformEffects(effects);
            await ProcessPendingEvents();
        }
        catch (InvalidOperationException)
        {
            LogUserTaskClaimRejected(activityInstanceId, userId, userGroups.Count);
            throw;
        }
    }

    public async Task UnclaimUserTask(Guid activityInstanceId)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogUserTaskUnclaimAttempt(activityInstanceId);

        var effects = _execution!.UnclaimUserTask(activityInstanceId);
        await PerformEffects(effects);
        await ProcessPendingEvents();
    }

    public async Task CompleteUserTask(Guid activityInstanceId, string userId, ExpandoObject variables)
    {
        EnsureVariablesWithinLimit(variables);
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogUserTaskCompleteAttempt(activityInstanceId, userId);

        var effects = _execution!.CompleteUserTask(activityInstanceId, userId, variables);
        await PerformEffects(effects);
        await ResolveExternalCompletions();
        await RunExecutionLoop();
        await ProcessPendingEvents();
    }

    public async Task FailUserTask(Guid activityInstanceId, string errorCode, string errorMessage)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogUserTaskFailAttempt(activityInstanceId, errorCode);

        var effects = _execution!.FailUserTask(activityInstanceId, errorCode, errorMessage);
        await PerformEffects(effects);
        await RunExecutionLoop();
        await ProcessPendingEvents();
    }

    public async Task CancelUserTask(Guid activityInstanceId, string? reason)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogUserTaskCancelAttempt(activityInstanceId, reason);

        var effects = _execution!.CancelUserTask(activityInstanceId, reason);
        await PerformEffects(effects);
        await ProcessPendingEvents();
    }

    public async Task CancelFromParent(string reason)
    {
        await EnsureExecution();
        SetWorkflowRequestContext();
        using var scope = BeginWorkflowScope();
        LogCancelFromParent(reason);

        var effects = _execution!.CancelInstance(reason);
        await PerformEffects(effects);
        await ProcessPendingEvents();
    }

    // ── State Facade ────────────────────────────────────────────────────

    public ValueTask<object?> GetVariable(Guid variablesId, string variableName)
        => ValueTask.FromResult(State.GetVariable(variablesId, variableName));

    public ValueTask<ExpandoObject> GetVariables(Guid variablesStateId)
        => ValueTask.FromResult(State.GetMergedVariables(variablesStateId));

    public ValueTask<ExpandoObject?> GetVariablesIfActive(Guid activityInstanceId, Guid variablesStateId, VariableSelection selection)
        => ValueTask.FromResult(State.HasActiveEntry(activityInstanceId)
            ? selection.Apply(State.GetMergedVariables(variablesStateId))
            : null);

    public ValueTask<ExpandoObject?> GetActiveActivityVariables(Guid activityInstanceId)
    {
        var entry = State.GetActiveActivities().FirstOrDefault(e => e.ActivityInstanceId == activityInstanceId);
        return ValueTask.FromResult(entry is null ? null : (ExpandoObject?)State.GetMergedVariables(entry.ExecutionVariablesId));
    }

    public ValueTask<IReadOnlyList<IActivityExecutionContext>> GetActiveActivities()
    {
        IReadOnlyList<IActivityExecutionContext> result = State.GetActiveActivities()
            .Select(e => (IActivityExecutionContext)new ActivityExecutionContextAdapter(e))
            .ToList().AsReadOnly();
        return ValueTask.FromResult(result);
    }

    public ValueTask<IReadOnlyList<IActivityExecutionContext>> GetCompletedActivities()
    {
        IReadOnlyList<IActivityExecutionContext> result = State.GetCompletedActivities()
            .Select(e => (IActivityExecutionContext)new ActivityExecutionContextAdapter(e))
            .ToList().AsReadOnly();
        return ValueTask.FromResult(result);
    }

    public ValueTask<IReadOnlyDictionary<Guid, ConditionSequenceState[]>> GetConditionSequenceStates()
    {
        IReadOnlyDictionary<Guid, ConditionSequenceState[]> result = State.ConditionSequenceStates
            .GroupBy(c => c.GatewayActivityInstanceId)
            .ToDictionary(g => g.Key, g => g.ToArray());
        return ValueTask.FromResult(result);
    }

    // In-silo reads for the test-only WorkflowInstanceInspector grain extension, so test probes
    // stay off the remotely callable grain interface. They return copies: no caller gets a
    // handle on the event-sourced state.
    internal IReadOnlyDictionary<Guid, TransactionOutcomeRecord> CopyTransactionOutcomes()
        => new Dictionary<Guid, TransactionOutcomeRecord>(State.TransactionOutcomes);

    internal IReadOnlyList<string> CopyPendingOperationKeys() => State.PendingOperations.Keys.ToList();

    internal IReadOnlyList<string> CopyAppliedOperationKeys() => State.AppliedOperations.Keys.ToList();

    internal WorkflowInstanceRow CopyReadModelRow() => WorkflowInstanceRow.From(State);

    public async ValueTask<InstanceStateSnapshot> GetStateSnapshot()
    {
        // The definition only fills in condition text; the snapshot is served without it, as the
        // read model does for a completed instance. An id that was never started has none.
        if (State.ProcessDefinitionId is not null)
        {
            try
            {
                await EnsureWorkflowDefinitionAsync();
            }
            catch (Exception ex)
            {
                LogStateSnapshotDefinitionUnavailable(ex);
            }
        }
        return InstanceStateSnapshots.From(State, _workflowDefinition, Version, isFromReadModel: false);
    }

    public ValueTask<IReadOnlyList<CompensationLogEntrySnapshot>> GetCompensationLog()
    {
        IReadOnlyList<CompensationLogEntrySnapshot> result = State.CompensationLog
            .OrderBy(e => e.CompletedAtSequence)
            .Select(ToCompensationSnapshot)
            .ToList()
            .AsReadOnly();
        LogCompensationLogReturned(result.Count);
        return ValueTask.FromResult(result);
    }

    private CompensationLogEntrySnapshot ToCompensationSnapshot(CompletedActivitySnapshot entry)
    {
        // Handler resolution: walk the cached BPMN definition to the enclosing scope of the
        // compensable activity, then read the boundary event's pre-resolved HandlerActivityId.
        // Returns null when the model has drifted or no compensation boundary exists.
        var scopeDef = _workflowDefinition?.FindScopeForActivity(entry.ActivityDefinitionId);
        var handlerId = scopeDef?.FindCompensationBoundary(entry.ActivityDefinitionId)?.HandlerActivityId;

        var variables = ((IDictionary<string, object?>)entry.VariablesSnapshot)
            .ToDictionary(kvp => kvp.Key, kvp => VariableValueFormatter.Format(kvp.Value));

        return new CompensationLogEntrySnapshot(
            entry.ActivityInstanceId,
            entry.ActivityDefinitionId,
            handlerId,
            entry.CompletedAtSequence,
            entry.ScopeId,
            entry.IsCompensated,
            variables);
    }

    public ValueTask<GatewayForkState?> FindForkByToken(Guid tokenId)
        => ValueTask.FromResult(State.FindForkByToken(tokenId));

    public ValueTask<ComplexGatewayJoinState?> GetComplexGatewayJoinState(Guid joinActivityInstanceId)
        => ValueTask.FromResult(_execution!.GetComplexGatewayJoinStateFor(joinActivityInstanceId));

    private sealed class WorkflowInstanceEffectContext : IEffectContext
    {
        private readonly WorkflowInstance _grain;

        public WorkflowInstanceEffectContext(WorkflowInstance grain) => _grain = grain;

        public IGrainFactory GrainFactory => _grain._grainFactory;

        public Guid WorkflowInstanceId => _grain.GetPrimaryKey();

        public bool IsInstanceTerminal => _grain.State.IsCompleted;

        public (string TimerActivityId, Guid HostActivityInstanceId)? FiredTimer => _grain._firedTimer;

        public Task PersistStateAsync() => _grain.DrainAndRaiseEvents();

        public Task EnsureInstancePersistedAsync() =>
            _grain._journalVersion == 0 ? _grain.DrainAndRaiseEvents() : Task.CompletedTask;

        public async Task ProcessFailureEffects(
            string activityId, Guid hostActivityInstanceId, Exception ex)
        {
            var failEffects = _grain._execution!.FailActivity(activityId, hostActivityInstanceId, ex);
            await _grain._effectDispatcher.DispatchAsync(failEffects, this);
        }

        public EscalationHandledResult? EscalationParentResult { get; private set; }

        public void SetEscalationParentResult(EscalationHandledResult result)
            => EscalationParentResult = result;
    }
}
