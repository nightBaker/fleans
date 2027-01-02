using System.Dynamic;
using Fleans.Application.LifecycleEvents;
using Fleans.Domain.Events;
using Fleans.Domain.States;

namespace Fleans.Application.Tests.LifecycleEvents;

[TestClass]
public class WorkflowLifecycleEventMapperTests
{
    /// <summary>
    /// The journal events that never become a public lifecycle event. A new domain event must be
    /// added here or mapped by <see cref="WorkflowLifecycleEventMapper"/> — a deliberate decision,
    /// so nothing internal leaks into the public contract and nothing public is silently missed.
    /// User-task ends come from <see cref="UserTaskUnregistered"/>, so <see cref="UserTaskCancelled"/>
    /// and <see cref="UserTaskFailed"/> stay internal (mapping them too would end a task twice).
    /// </summary>
    private static readonly HashSet<string> InternalEvents =
    [
        "WorkflowStarted", "ExecutionStarted",
        "ActivitySpawned", "ActivityExecutionStarted", "ActivityCompleted", "ActivityFailed",
        "ActivityExecutionReset", "ActivityCancelled", "MultiInstanceTotalSet",
        "VariablesMerged", "ChildVariableScopeCreated", "VariableScopeCloned", "VariableScopeTrimmed",
        "VariableScopesRemoved", "ActivityInputScopeOpened", "ScopeHostExecutionScopeOpened",
        "ConditionSequencesAdded", "ConditionSequenceEvaluated",
        "GatewayForkCreated", "GatewayForkTokenAdded", "GatewayForkRemoved",
        "ComplexGatewayJoinStateCreated", "ComplexGatewayJoinStateTokenIncremented",
        "ComplexGatewayJoinStateFired", "ComplexGatewayJoinStateRemoved",
        "ParentInfoSet", "ChildWorkflowLinked",
        "UserTaskCancelled", "UserTaskFailed", "UserTaskRedefined",
        "EscalationUncaughtRaised", "CustomTaskClaimed", "CustomTaskClaimReleased", "TimerCycleUpdated",
        "ConditionalWatcherRegistered", "ConditionalWatcherFired", "ConditionalWatcherCleared",
        "ConditionalWatcherResultUpdated",
        "CompensableActivitySnapshotRecorded", "CompensationWalkStarted", "CompensationThrowQueued",
        "CompensationHandlerSpawned", "CompensationEntryMarkedCompensated", "CompensationWalkCompleted",
        "CompensationWalkFailed", "CompensationWalkAborted", "TransactionOutcomeSet",
        "InstanceMigrated", "PendingEventEnqueued", "PendingEventDrained", "PendingEventApplied",
        "MessageDeliveryApplied", "MessageSubscribed",
    ];

    [TestMethod]
    public void Every_domain_event_is_either_mapped_or_listed_as_internal()
    {
        // Arrange
        var all = typeof(WorkflowEvent).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(WorkflowEvent)) && !t.IsAbstract)
            .ToList();
        var mapped = WorkflowLifecycleEventMapper.MappedEventTypes.Select(t => t.Name).ToHashSet();

        // Act
        var undecided = all.Where(t => !mapped.Contains(t.Name) && !InternalEvents.Contains(t.Name)).Select(t => t.Name).ToList();
        var both = mapped.Intersect(InternalEvents).ToList();
        var stale = InternalEvents.Where(name => all.All(t => t.Name != name)).ToList();

        // Assert
        Assert.IsEmpty(undecided,
            $"Decide whether these domain events are public (map them in WorkflowLifecycleEventMapper) or internal (list them here): {string.Join(", ", undecided)}");
        Assert.IsEmpty(both, $"Listed as internal but mapped: {string.Join(", ", both)}");
        Assert.IsEmpty(stale, $"Listed as internal but no longer exist: {string.Join(", ", stale)}");
    }

    [TestMethod]
    public void Internal_events_map_to_nothing_and_public_ones_carry_their_journal_position()
    {
        // Arrange
        var state = new WorkflowInstanceState();
        var at = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        WorkflowEvent[] batch =
        [
            new VariablesMerged(Guid.NewGuid(), new ExpandoObject()) { OccurredAt = at },
            new WorkflowCancelled("operator") { OccurredAt = at },
            new WorkflowCompleted { OccurredAt = at },
        ];

        // Act
        var events = WorkflowLifecycleEventMapper.Map(batch, state, "order-process", firstSequence: 41);

        // Assert
        Assert.HasCount(2, events);
        Assert.AreEqual(LifecycleEventType.WorkflowCancelled, events[0].Type);
        Assert.AreEqual("operator", events[0].Reason);
        Assert.AreEqual(42, events[0].Sequence);
        Assert.AreEqual(LifecycleEventType.WorkflowCompleted, events[1].Type);
        Assert.AreEqual(43, events[1].Sequence);
        Assert.AreEqual($"{state.Id:D}:43", events[1].EventId);
        Assert.AreEqual("order-process", events[1].WorkflowId);
        Assert.AreEqual(at, events[1].OccurredAt);
    }

    [TestMethod]
    public void Filter_matches_on_type_process_and_instance()
    {
        // Arrange
        var instanceId = Guid.NewGuid();
        var evt = new WorkflowLifecycleEvent(LifecycleEventType.UserTaskCreated, instanceId, "p", null, null, default, 1);

        // Act + Assert
        Assert.IsTrue(new LifecycleEventFilter([], ProcessScope.All).Matches(evt));
        Assert.IsTrue(new LifecycleEventFilter([LifecycleEventType.UserTaskCreated], ProcessScope.All, "p", instanceId).Matches(evt));
        Assert.IsFalse(new LifecycleEventFilter([LifecycleEventType.WorkflowCompleted], ProcessScope.All).Matches(evt));
        Assert.IsFalse(new LifecycleEventFilter([], ProcessScope.All, WorkflowId: "other").Matches(evt));
        Assert.IsTrue(new LifecycleEventFilter([], new ProcessScope(false, ["p"], [])).Matches(evt));
        Assert.IsFalse(new LifecycleEventFilter([], new ProcessScope(false, ["other"], ["P"])).Matches(evt));
        Assert.IsFalse(new LifecycleEventFilter([], new ProcessScope(false, ["other"], []), WorkflowInstanceId: instanceId).Matches(evt));
        Assert.IsFalse(new LifecycleEventFilter([], ProcessScope.All, WorkflowInstanceId: Guid.NewGuid()).Matches(evt));
    }
}
