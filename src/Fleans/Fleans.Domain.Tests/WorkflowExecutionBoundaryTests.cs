using System.Dynamic;
using Fleans.Domain.Aggregates;
using Fleans.Domain.Activities;
using Fleans.Domain.Effects;
using Fleans.Domain.Events;
using Fleans.Domain.Sequences;
using Fleans.Domain.States;

namespace Fleans.Domain.Tests;

[TestClass]
public class WorkflowExecutionBoundaryTests
{
    // --- Helpers ---

    private static (WorkflowExecution execution, WorkflowInstanceState state, WorkflowDefinition definition)
        CreateStartedExecution(
            List<Activity> activities,
            List<SequenceFlow> flows,
            List<MessageDefinition>? messages = null,
            List<SignalDefinition>? signals = null)
    {
        var definition = new WorkflowDefinition
        {
            WorkflowId = "wf1",
            Activities = activities,
            SequenceFlows = flows,
            ProcessDefinitionId = "pd1",
            Messages = messages ?? [],
            Signals = signals ?? []
        };
        var state = new WorkflowInstanceState();
        var execution = new WorkflowExecution(state, definition);
        execution.Start();
        return (execution, state, definition);
    }

    /// <summary>
    /// Creates a started workflow with a task that has been spawned and is executing.
    /// The task has boundary events as specified by the caller.
    /// Layout: start -> task -> end  (plus boundaries)
    /// </summary>
    private static (WorkflowExecution execution, WorkflowInstanceState state, ActivityInstanceEntry taskEntry)
        CreateWithExecutingTask(
            List<Activity> extraActivities,
            List<SequenceFlow> extraFlows,
            List<MessageDefinition>? messages = null,
            List<SignalDefinition>? signals = null)
    {
        var start = new StartEvent("start1");
        var task = new ScriptTask("task1", "return 1;");
        var end = new EndEvent("end1");

        var activities = new List<Activity> { start, task, end };
        activities.AddRange(extraActivities);

        var flows = new List<SequenceFlow>
        {
            new("seq1", start, task),
            new("seq2", task, end)
        };
        flows.AddRange(extraFlows);

        var (execution, state, _) = CreateStartedExecution(activities, flows, messages, signals);

        // Complete start -> spawn task
        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(task)])
        ]);

        var taskEntry = state.GetActiveActivities().First(e => e.ActivityId == "task1");
        execution.MarkExecuting(taskEntry.ActivityInstanceId);
        execution.ClearUncommittedEvents();

        return (execution, state, taskEntry);
    }

    // =========================================================================
    // Interrupting Boundary Timer
    // =========================================================================

    [TestMethod]
    public void InterruptingBoundaryTimer_ShouldNotUnregisterTheFiredTimer()
    {
        // #759 — the fired timer's own TimerCallbackGrain is the caller of HandleTimerFired
        // (non-reentrant). Emitting UnregisterTimerEffect for it makes WorkflowInstance call
        // back into that busy grain and deadlock until the Orleans response timeout. The
        // callback grain unregisters its own reminder after HandleTimerFired returns.
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"), IsInterrupting: true);
        var otherTimer = new BoundaryTimerEvent(
            "bt2", "task1", new TimerDefinition(TimerType.Duration, "PT1H"), IsInterrupting: true);
        var handler1 = new ScriptTask("handler1", "return 1;");
        var handler2 = new ScriptTask("handler2", "return 2;");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, otherTimer, handler1, handler2],
            [new("seq-bt1", boundaryTimer, handler1), new("seq-bt2", otherTimer, handler2)]);

        var effects = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);

        var unregTimer = effects.OfType<UnregisterTimerEffect>().Single();
        Assert.AreEqual("bt2", unregTimer.TimerActivityId,
            "Only the sibling timer should be unregistered; the fired timer cleans itself up");
        Assert.IsTrue(taskEntry.IsCancelled);
    }

    /// <summary>
    /// Layout: start -> catchActivity -> end (plus boundaries). Returns the executing catch entry.
    /// </summary>
    private static (WorkflowExecution execution, WorkflowInstanceState state, ActivityInstanceEntry catchEntry)
        CreateWithExecutingCatch(
            Activity catchActivity,
            List<Activity> extraActivities,
            List<SequenceFlow> extraFlows,
            List<MessageDefinition>? messages = null,
            List<SignalDefinition>? signals = null)
    {
        var start = new StartEvent("start1");
        var end = new EndEvent("end1");
        var activities = new List<Activity> { start, catchActivity, end };
        activities.AddRange(extraActivities);
        var flows = new List<SequenceFlow>
        {
            new("seq1", start, catchActivity),
            new("seq2", catchActivity, end)
        };
        flows.AddRange(extraFlows);

        var (execution, state, _) = CreateStartedExecution(activities, flows, messages, signals);

        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(catchActivity)])
        ]);

        var catchEntry = state.GetActiveActivities().First(e => e.ActivityId == catchActivity.ActivityId);
        execution.MarkExecuting(catchEntry.ActivityInstanceId);
        execution.ClearUncommittedEvents();
        return (execution, state, catchEntry);
    }

    [TestMethod]
    public void InterruptingBoundaryTimer_OnMessageCatch_ShouldUnsubscribeHostMessage()
    {
        // #759 — the interrupted catch's own message subscription must be released, or the
        // correlation grain stays subscribed and the next instance with the same key fails.
        var msgDef = new MessageDefinition("msg1", "neverArrives", "corrKey");
        var msgCatch = new MessageIntermediateCatchEvent("catch1", "msg1");
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "catch1", new TimerDefinition(TimerType.Duration, "PT5S"), IsInterrupting: true);
        var handler = new ScriptTask("handler1", "return 1;");

        var (execution, state, catchEntry) = CreateWithExecutingCatch(
            msgCatch, [boundaryTimer, handler], [new("seq-bt", boundaryTimer, handler)],
            messages: [msgDef]);
        var vars = new ExpandoObject();
        ((IDictionary<string, object?>)vars)["corrKey"] = "never-match";
        state.MergeState(catchEntry.VariablesId, vars);
        execution.ProcessCommands(
            [new RegisterMessageCommand(catchEntry.VariablesId, "msg1", "catch1", false)], catchEntry.ActivityInstanceId);

        var effects = execution.HandleTimerFired("bt1", catchEntry.ActivityInstanceId);

        Assert.IsTrue(catchEntry.IsCancelled);
        var unsub = effects.OfType<UnsubscribeMessageEffect>().Single();
        Assert.AreEqual("neverArrives", unsub.MessageName);
        Assert.AreEqual("never-match", unsub.CorrelationKey);
        Assert.IsFalse(effects.OfType<UnregisterTimerEffect>().Any(),
            "The fired boundary timer must not be unregistered from inside HandleTimerFired");
    }

    [TestMethod]
    public void InterruptingBoundaryTimer_OnSignalCatch_ShouldUnsubscribeHostSignal()
    {
        var sigDef = new SignalDefinition("sig1", "GoSignal");
        var sigCatch = new SignalIntermediateCatchEvent("catch1", "sig1");
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "catch1", new TimerDefinition(TimerType.Duration, "PT5S"), IsInterrupting: true);
        var handler = new ScriptTask("handler1", "return 1;");

        var (execution, _, catchEntry) = CreateWithExecutingCatch(
            sigCatch, [boundaryTimer, handler], [new("seq-bt", boundaryTimer, handler)],
            signals: [sigDef]);

        var effects = execution.HandleTimerFired("bt1", catchEntry.ActivityInstanceId);

        Assert.IsTrue(catchEntry.IsCancelled);
        var unsub = effects.OfType<UnsubscribeSignalEffect>().Single();
        Assert.AreEqual("GoSignal", unsub.SignalName);
        Assert.AreEqual("catch1", unsub.ActivityId);
    }

    [TestMethod]
    public void InterruptingBoundarySignal_OnTimerCatch_ShouldUnregisterHostTimer()
    {
        var sigDef = new SignalDefinition("sig1", "StopSignal");
        var timerCatch = new TimerIntermediateCatchEvent(
            "catch1", new TimerDefinition(TimerType.Duration, "PT1H"));
        var boundarySig = new SignalBoundaryEvent("bs1", "catch1", "sig1", IsInterrupting: true);
        var handler = new ScriptTask("handler1", "return 1;");

        var (execution, _, catchEntry) = CreateWithExecutingCatch(
            timerCatch, [boundarySig, handler], [new("seq-bs", boundarySig, handler)],
            signals: [sigDef]);

        var effects = execution.HandleSignalDelivery("bs1", catchEntry.ActivityInstanceId);

        Assert.IsTrue(catchEntry.IsCancelled);
        var unreg = effects.OfType<UnregisterTimerEffect>().Single();
        Assert.AreEqual("catch1", unreg.TimerActivityId);
        Assert.AreEqual(catchEntry.ActivityInstanceId, unreg.HostActivityInstanceId);
    }

    [TestMethod]
    public void NonInterruptingBoundaryTimer_OnMessageCatch_ShouldKeepHostSubscription()
    {
        var msgDef = new MessageDefinition("msg1", "neverArrives", "corrKey");
        var msgCatch = new MessageIntermediateCatchEvent("catch1", "msg1");
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "catch1", new TimerDefinition(TimerType.Duration, "PT5S"), IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 1;");

        var (execution, state, catchEntry) = CreateWithExecutingCatch(
            msgCatch, [boundaryTimer, handler], [new("seq-bt", boundaryTimer, handler)],
            messages: [msgDef]);
        var vars = new ExpandoObject();
        ((IDictionary<string, object?>)vars)["corrKey"] = "k1";
        state.MergeState(catchEntry.VariablesId, vars);

        var effects = execution.HandleTimerFired("bt1", catchEntry.ActivityInstanceId);

        Assert.IsFalse(catchEntry.IsCompleted, "Non-interrupting boundary leaves the catch active");
        Assert.IsFalse(effects.OfType<UnsubscribeMessageEffect>().Any());
    }

    [TestMethod]
    public void InterruptingBoundaryTimer_ShouldCancelAttachedAndSpawnBoundary()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"), IsInterrupting: true);
        var handler = new ScriptTask("handler1", "return 'h';");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);

        execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);

        var events = execution.GetUncommittedEvents();
        var spawned = events.OfType<ActivitySpawned>().Single();
        Assert.AreEqual("bt1", spawned.ActivityId);
        Assert.AreEqual("BoundaryTimerEvent", spawned.ActivityType);
        Assert.AreEqual(taskEntry.VariablesId, spawned.VariablesId);
        Assert.AreEqual(taskEntry.ScopeId, spawned.ScopeId);

        // Attached activity should be cancelled
        Assert.IsTrue(taskEntry.IsCompleted);
        Assert.IsTrue(taskEntry.IsCancelled);
        Assert.IsTrue(taskEntry.CancellationReason!.Contains("boundary event"));
    }

    [TestMethod]
    public void InterruptingBoundaryTimer_ShouldCancelScopeChildren()
    {
        // Task with a sub-scope child (simulated via manually adding scope entries)
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"), IsInterrupting: true);
        var handler = new ScriptTask("handler1", "return 'h';");

        // Create a subprocess with children attached to the task
        var start = new StartEvent("start1");
        var subStart = new StartEvent("sub-start");
        var subTask = new ScriptTask("sub-task1", "return 1;");
        var subProcess = new SubProcess("task1")
        {
            Activities = [subStart, subTask],
            SequenceFlows = [new SequenceFlow("sub-seq1", subStart, subTask)]
        };
        var end = new EndEvent("end1");

        var definition = new WorkflowDefinition
        {
            WorkflowId = "wf1",
            Activities = [start, subProcess, end, boundaryTimer, handler],
            SequenceFlows =
            [
                new("seq1", start, subProcess),
                new("seq2", subProcess, end),
                new("seq-bt", boundaryTimer, handler)
            ],
            ProcessDefinitionId = "pd1"
        };

        var state = new WorkflowInstanceState();
        var execution = new WorkflowExecution(state, definition);
        execution.Start();

        // Complete start -> spawn subprocess
        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(subProcess)])
        ]);

        var subEntry = state.GetActiveActivities().First(e => e.ActivityId == "task1");
        execution.MarkExecuting(subEntry.ActivityInstanceId);

        // Open subprocess -> spawn sub-start inside scope
        var effects = execution.ProcessCommands(
            [new OpenSubProcessCommand(subProcess, subEntry.VariablesId)],
            subEntry.ActivityInstanceId);

        var subStartEntry = state.GetActiveActivities().First(e => e.ActivityId == "sub-start");
        execution.MarkExecuting(subStartEntry.ActivityInstanceId);
        execution.MarkCompleted(subStartEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(subStartEntry.ActivityInstanceId, "sub-start",
                [new ActivityTransition(subTask)])
        ]);
        var subTaskEntry = state.GetActiveActivities().First(e => e.ActivityId == "sub-task1");
        execution.MarkExecuting(subTaskEntry.ActivityInstanceId);
        execution.ClearUncommittedEvents();

        // Fire boundary timer on the subprocess host
        execution.HandleTimerFired("bt1", subEntry.ActivityInstanceId);

        var events = execution.GetUncommittedEvents();
        var cancelled = events.OfType<ActivityCancelled>().ToList();

        // Both the host (subProcess) and the scope child (subTask) should be cancelled
        Assert.AreEqual(2, cancelled.Count);
        var cancelledIds = cancelled.Select(c => c.ActivityInstanceId).ToHashSet();
        Assert.IsTrue(cancelledIds.Contains(subEntry.ActivityInstanceId));
        Assert.IsTrue(cancelledIds.Contains(subTaskEntry.ActivityInstanceId));
    }

    [TestMethod]
    public void InterruptingBoundaryTimer_ShouldUnsubscribeOtherBoundarySubscriptions()
    {
        // Task with timer + message + signal boundaries; timer fires
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"));
        var boundaryMsg = new MessageBoundaryEvent("bm1", "task1", "msgDef1");
        var boundarySig = new SignalBoundaryEvent("bs1", "task1", "sigDef1");
        var handler1 = new ScriptTask("handler1", "return 1;");
        var handler2 = new ScriptTask("handler2", "return 2;");
        var handler3 = new ScriptTask("handler3", "return 3;");

        var msgDef = new MessageDefinition("msgDef1", "OrderMsg", "= orderId");
        var sigDef = new SignalDefinition("sigDef1", "AlertSig");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, boundaryMsg, boundarySig, handler1, handler2, handler3],
            [
                new("seq-bt", boundaryTimer, handler1),
                new("seq-bm", boundaryMsg, handler2),
                new("seq-bs", boundarySig, handler3)
            ],
            messages: [msgDef],
            signals: [sigDef]);

        // Set correlation variable
        var varsId = state.VariableStates.First().Id;
        var vars = new ExpandoObject();
        ((IDictionary<string, object?>)vars)["orderId"] = "order-999";
        state.MergeState(varsId, vars);
        execution.ProcessCommands(
            [new RegisterMessageCommand(varsId, "msgDef1", "bm1", true)], taskEntry.ActivityInstanceId);

        var effects = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);

        // Timer fired, so it must NOT appear in unregister effects (its callback grain
        // cleans itself up — see InterruptingBoundaryTimer_ShouldNotUnregisterTheFiredTimer).
        // Message and signal boundaries should be unsubscribed
        Assert.IsFalse(effects.OfType<UnregisterTimerEffect>().Any());
        var unsubMsg = effects.OfType<UnsubscribeMessageEffect>().Single();
        Assert.AreEqual("OrderMsg", unsubMsg.MessageName);
        Assert.AreEqual("order-999", unsubMsg.CorrelationKey);

        var unsubSig = effects.OfType<UnsubscribeSignalEffect>().Single();
        Assert.AreEqual("AlertSig", unsubSig.SignalName);
    }

    // =========================================================================
    // Non-Interrupting Boundary Timer
    // =========================================================================

    [TestMethod]
    public void NonInterruptingBoundaryTimer_ShouldLeaveAttachedActivityRunning()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"), IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);

        execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);

        // Attached activity should still be active (not cancelled, not completed)
        Assert.IsFalse(taskEntry.IsCompleted);
        Assert.IsFalse(taskEntry.IsCancelled);
        Assert.IsTrue(taskEntry.IsExecuting);
    }

    [TestMethod]
    public void NonInterruptingBoundaryTimer_ShouldCloneVariableScope()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"), IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);

        // Set a variable so we can verify it's cloned
        var vars = new ExpandoObject();
        ((IDictionary<string, object?>)vars)["x"] = 42;
        state.MergeState(taskEntry.VariablesId, vars);

        execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);

        var events = execution.GetUncommittedEvents();

        // Should have cloned the variable scope
        var cloned = events.OfType<VariableScopeCloned>().Single();
        Assert.AreEqual(taskEntry.VariablesId, cloned.SourceScopeId);

        // Spawned boundary entry should use the cloned scope
        var spawned = events.OfType<ActivitySpawned>().Single();
        Assert.AreEqual("bt1", spawned.ActivityId);
        Assert.AreEqual("BoundaryTimerEvent", spawned.ActivityType);
        Assert.AreEqual(taskEntry.ScopeId, spawned.ScopeId);
        Assert.AreEqual(cloned.NewScopeId, spawned.VariablesId);
        Assert.AreNotEqual(taskEntry.VariablesId, spawned.VariablesId);

        // Verify cloned scope has the original variable
        var clonedValue = state.GetVariable(cloned.NewScopeId, "x");
        Assert.AreEqual(42, clonedValue);
    }

    [TestMethod]
    public void NonInterruptingBoundaryTimer_CycleTimer_ShouldReturnReRegisterEffect()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Cycle, "R3/PT10S"), IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);

        var effects = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);

        // Should return a RegisterTimerEffect for the next cycle
        var registerEffect = effects.OfType<RegisterTimerEffect>().Single();
        Assert.AreEqual(state.Id, registerEffect.WorkflowInstanceId);
        Assert.AreEqual(taskEntry.ActivityInstanceId, registerEffect.HostActivityInstanceId);
        Assert.AreEqual("bt1", registerEffect.TimerActivityId);
        Assert.AreEqual(TimeSpan.FromSeconds(10), registerEffect.DueTime);
    }

    [TestMethod]
    public void NonInterruptingBoundaryTimer_LastCycleRepetition_ShouldNotReRegister()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Cycle, "R1/PT10S"), IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);

        var effects = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);

        // Last repetition — no re-register
        Assert.AreEqual(0, effects.OfType<RegisterTimerEffect>().Count());
    }

    [TestMethod]
    public void NonInterruptingBoundaryTimer_CycleTimer_ShouldDecrementAndStopAfterAllRepetitions()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Cycle, "R3/PT10S"), IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);

        // Fire 1: R3 -> R2 (should re-register)
        var effects1 = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);
        Assert.AreEqual(1, effects1.OfType<RegisterTimerEffect>().Count());

        // Complete the spawned boundary handler so state is clean for next fire
        var handler1 = state.GetActiveActivities().First(e => e.ActivityId == "bt1");
        execution.MarkExecuting(handler1.ActivityInstanceId);
        execution.MarkCompleted(handler1.ActivityInstanceId, new ExpandoObject());

        // Fire 2: R2 -> R1 (should re-register)
        var effects2 = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);
        Assert.AreEqual(1, effects2.OfType<RegisterTimerEffect>().Count());

        var handler2 = state.GetActiveActivities().First(e => e.ActivityId == "bt1");
        execution.MarkExecuting(handler2.ActivityInstanceId);
        execution.MarkCompleted(handler2.ActivityInstanceId, new ExpandoObject());

        // Fire 3: R1 -> done (should NOT re-register)
        var effects3 = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);
        Assert.AreEqual(0, effects3.OfType<RegisterTimerEffect>().Count());
    }

    [TestMethod]
    public void NonInterruptingBoundaryTimer_CycleTimer_AnOlderTickThanTheLastFired_FiresAndReArmsNothing()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Cycle, "R5/PT1H"), IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");
        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);
        var first = DateTimeOffset.UtcNow;
        execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId, first);
        execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId, first.AddHours(1));
        var handlers = state.GetActiveActivities().Count(e => e.ActivityId == "bt1");

        // A leftover reminder of the first repetition ticks again (#1137).
        var effects = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId, first);

        Assert.AreEqual(2, handlers);
        Assert.AreEqual(0, effects.Count, "re-arming would push back the repetition already scheduled");
        Assert.AreEqual(handlers, state.GetActiveActivities().Count(e => e.ActivityId == "bt1"));
    }

    [TestMethod]
    public void NonInterruptingMultipleBoundary_TimerTickRedelivered_FiresOnce()
    {
        var boundary = new MultipleBoundaryEvent("multi1", "task1",
            [new TimerEventDef(new TimerDefinition(TimerType.Duration, "PT1H")), new SignalEventDef("sig1")],
            IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");
        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundary, handler],
            [new("seq-multi", boundary, handler)]);
        var dueAt = DateTimeOffset.UtcNow;

        execution.HandleTimerFired("multi1", taskEntry.ActivityInstanceId, dueAt);
        var redelivered = execution.HandleTimerFired("multi1", taskEntry.ActivityInstanceId, dueAt);

        Assert.AreEqual(0, redelivered.Count);
        Assert.AreEqual(1, state.GetActiveActivities().Count(e => e.ActivityId == "multi1"),
            "one timer, one boundary path (#1137)");
        Assert.IsTrue(execution.IsTimerFireStale("multi1", taskEntry.ActivityInstanceId));
    }

    [TestMethod]
    public void NonInterruptingBoundaryTimer_InfiniteCycle_ShouldAlwaysReRegister()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Cycle, "R/PT10S"), IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);

        // Fire multiple times — infinite cycle should always re-register
        for (var i = 0; i < 5; i++)
        {
            var effects = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);
            Assert.AreEqual(1, effects.OfType<RegisterTimerEffect>().Count(),
                $"Expected re-register on fire #{i + 1}");

            var handlerEntry = state.GetActiveActivities().First(e => e.ActivityId == "bt1");
            execution.MarkExecuting(handlerEntry.ActivityInstanceId);
            execution.MarkCompleted(handlerEntry.ActivityInstanceId, new ExpandoObject());
        }
    }

    [TestMethod]
    public void NonInterruptingBoundaryTimer_DurationTimer_ShouldNotReRegister()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"), IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);

        var effects = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);

        // Duration timers don't re-register
        Assert.AreEqual(0, effects.OfType<RegisterTimerEffect>().Count());
    }

    // =========================================================================
    // Interrupting Boundary Message
    // =========================================================================

    [TestMethod]
    public void InterruptingBoundaryMessage_ShouldCancelAttachedAndSpawnBoundary()
    {
        var boundaryMsg = new MessageBoundaryEvent("bm1", "task1", "msgDef1", IsInterrupting: true);
        var handler = new ScriptTask("handler1", "return 'h';");
        var msgDef = new MessageDefinition("msgDef1", "OrderMsg", "= orderId");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryMsg, handler],
            [new("seq-bm", boundaryMsg, handler)],
            messages: [msgDef]);

        var varsId = state.VariableStates.First().Id;
        var vars = new ExpandoObject();
        ((IDictionary<string, object?>)vars)["orderId"] = "order-1";
        state.MergeState(varsId, vars);

        var deliveredVars = new ExpandoObject();
        ((IDictionary<string, object?>)deliveredVars)["status"] = "received";

        execution.HandleMessageDelivery("bm1", taskEntry.ActivityInstanceId, deliveredVars);

        var events = execution.GetUncommittedEvents();

        // Attached activity cancelled
        var cancelled = events.OfType<ActivityCancelled>().Single();
        Assert.AreEqual(taskEntry.ActivityInstanceId, cancelled.ActivityInstanceId);

        // Boundary spawned
        var spawned = events.OfType<ActivitySpawned>().Single();
        Assert.AreEqual("bm1", spawned.ActivityId);
        Assert.AreEqual("MessageBoundaryEvent", spawned.ActivityType);
    }

    [TestMethod]
    public void InterruptingBoundaryMessage_ShouldSkipFiredMessageInUnsubscribe()
    {
        // Task with two message boundaries; message 1 fires
        var boundaryMsg1 = new MessageBoundaryEvent("bm1", "task1", "msgDef1", IsInterrupting: true);
        var boundaryMsg2 = new MessageBoundaryEvent("bm2", "task1", "msgDef2", IsInterrupting: true);
        var handler1 = new ScriptTask("handler1", "return 1;");
        var handler2 = new ScriptTask("handler2", "return 2;");

        var msgDef1 = new MessageDefinition("msgDef1", "OrderMsg", "= orderId");
        var msgDef2 = new MessageDefinition("msgDef2", "PaymentMsg", "= orderId");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryMsg1, boundaryMsg2, handler1, handler2],
            [
                new("seq-bm1", boundaryMsg1, handler1),
                new("seq-bm2", boundaryMsg2, handler2)
            ],
            messages: [msgDef1, msgDef2]);

        var varsId = state.VariableStates.First().Id;
        var vars = new ExpandoObject();
        ((IDictionary<string, object?>)vars)["orderId"] = "order-1";
        state.MergeState(varsId, vars);
        execution.ProcessCommands(
        [
            new RegisterMessageCommand(varsId, "msgDef1", "bm1", true),
            new RegisterMessageCommand(varsId, "msgDef2", "bm2", true)
        ], taskEntry.ActivityInstanceId);

        var effects = execution.HandleMessageDelivery(
            "bm1", taskEntry.ActivityInstanceId, new ExpandoObject());

        // OrderMsg (bm1) fired — should NOT be in unsubscribe
        // PaymentMsg (bm2) should be unsubscribed
        var unsubMsgs = effects.OfType<UnsubscribeMessageEffect>().ToList();
        Assert.AreEqual(1, unsubMsgs.Count);
        Assert.AreEqual("PaymentMsg", unsubMsgs[0].MessageName);
    }

    // =========================================================================
    // Non-Interrupting Boundary Message
    // =========================================================================

    [TestMethod]
    public void NonInterruptingBoundaryMessage_DeliveryWithOperationId_IsRecorded_RepeatIsRecognised_AndRearmed()
    {
        // Arrange
        var (execution, state, taskEntry) = CreateNonInterruptingMessageBoundary();

        // Act
        execution.HandleMessageDelivery("op-1", "bm1", taskEntry.ActivityInstanceId, new ExpandoObject());
        var rearm = execution.RearmMessageSubscription("bm1", taskEntry.ActivityInstanceId);

        // Assert — recorded in the same batch, recognised by its id only (#1155)
        var applied = execution.GetUncommittedEvents().OfType<MessageDeliveryApplied>().Single();
        Assert.AreEqual(taskEntry.ActivityInstanceId, applied.HostActivityInstanceId);
        Assert.AreEqual("op-1", applied.OperationId);
        Assert.IsTrue(execution.IsMessageDeliveryApplied("op-1", "bm1", taskEntry.ActivityInstanceId));
        Assert.IsFalse(execution.IsMessageDeliveryApplied("op-2", "bm1", taskEntry.ActivityInstanceId), "a distinct message is not a repeat");
        var subscribe = rearm.OfType<SubscribeMessageEffect>().Single();
        Assert.AreEqual("OrderMsg", subscribe.MessageName);
        Assert.AreEqual("order-1", subscribe.CorrelationKey);
    }

    [TestMethod]
    public void NonInterruptingBoundaryMessage_KeepsTheLastDeliveriesOfTheListener_AndDropsTheOldest()
    {
        // Arrange
        var (execution, state, taskEntry) = CreateNonInterruptingMessageBoundary();
        var kept = WorkflowInstanceState.MessageDeliveriesKeptPerListener;
        for (var i = 1; i <= kept; i++)
            execution.HandleMessageDelivery($"op-{i}", "bm1", taskEntry.ActivityInstanceId, new ExpandoObject());
        var firstKeptWhileFull = execution.IsMessageDeliveryApplied("op-1", "bm1", taskEntry.ActivityInstanceId);

        // Act
        execution.HandleMessageDelivery($"op-{kept + 1}", "bm1", taskEntry.ActivityInstanceId, new ExpandoObject());

        // Assert — a repeat behind a few later messages is still recognised; the record stays bounded
        Assert.IsTrue(firstKeptWhileFull);
        Assert.IsFalse(execution.IsMessageDeliveryApplied("op-1", "bm1", taskEntry.ActivityInstanceId));
        Assert.IsTrue(execution.IsMessageDeliveryApplied("op-2", "bm1", taskEntry.ActivityInstanceId));
        Assert.AreEqual(kept, state.AppliedMessageDeliveries.Count);
    }

    [TestMethod]
    public void MessageDelivery_ToAFinishedHost_RecordsNothing_AndFinishedHostRecordsArePruned()
    {
        // Arrange
        var (execution, state, taskEntry) = CreateNonInterruptingMessageBoundary();
        execution.HandleMessageDelivery("op-1", "bm1", taskEntry.ActivityInstanceId, new ExpandoObject());
        execution.CompleteActivity("task1", taskEntry.ActivityInstanceId, new ExpandoObject());
        execution.ClearUncommittedEvents();

        // Act
        execution.HandleMessageDelivery("op-2", "bm1", taskEntry.ActivityInstanceId, new ExpandoObject());
        var rearm = execution.RearmMessageSubscription("bm1", taskEntry.ActivityInstanceId);
        var pruned = state.RemoveMessageDeliveriesOfFinishedHosts();

        // Assert — a stale delivery applies and records nothing; the host's record goes at pruning
        Assert.AreEqual(0, execution.GetUncommittedEvents().Count);
        Assert.AreEqual(0, rearm.Count);
        Assert.AreEqual(1, pruned);
        Assert.AreEqual(0, state.AppliedMessageDeliveries.Count);
    }

    private static (WorkflowExecution execution, WorkflowInstanceState state, ActivityInstanceEntry taskEntry)
        CreateNonInterruptingMessageBoundary() => CreateSubscribedMessageBoundary(isInterrupting: false);

    /// <summary>task1 executing, with message boundary bm1 subscribed to OrderMsg with key order-1.</summary>
    private static (WorkflowExecution execution, WorkflowInstanceState state, ActivityInstanceEntry taskEntry)
        CreateSubscribedMessageBoundary(bool isInterrupting)
    {
        var boundaryMsg = new MessageBoundaryEvent("bm1", "task1", "msgDef1", IsInterrupting: isInterrupting);
        var handler = new ScriptTask("handler1", "return 'h';");
        var msgDef = new MessageDefinition("msgDef1", "OrderMsg", "= orderId");
        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryMsg, handler],
            [new("seq-bm", boundaryMsg, handler)],
            messages: [msgDef]);
        var vars = new ExpandoObject();
        ((IDictionary<string, object?>)vars)["orderId"] = "order-1";
        state.MergeState(state.VariableStates.First().Id, vars);
        execution.ProcessCommands(
            [new RegisterMessageCommand(state.VariableStates.First().Id, "msgDef1", "bm1", true)],
            taskEntry.ActivityInstanceId);
        return (execution, state, taskEntry);
    }

    private static void SetOrderId(WorkflowInstanceState state, object? value)
    {
        var vars = new ExpandoObject();
        ((IDictionary<string, object?>)vars)["orderId"] = value;
        state.MergeState(state.VariableStates.First().Id, vars);
    }

    // =========================================================================
    // A listener keeps the key it subscribed with (#1258)
    // =========================================================================

    [TestMethod]
    public void BoundaryMessage_Subscribing_JournalsTheKeyOfTheListener()
    {
        // Arrange / Act
        var (execution, state, taskEntry) = CreateSubscribedMessageBoundary(isInterrupting: true);

        // Assert
        var subscribed = execution.GetUncommittedEvents().OfType<MessageSubscribed>().Single();
        Assert.AreEqual(
            new MessageSubscribed(taskEntry.ActivityInstanceId, "bm1", "OrderMsg", "order-1") { OccurredAt = subscribed.OccurredAt },
            subscribed);
        Assert.AreEqual(
            new SubscribedMessage(taskEntry.ActivityInstanceId, "bm1", "OrderMsg", "order-1"),
            state.SubscribedMessages.Single());
    }

    [TestMethod]
    public void BoundaryMessage_CorrelationVariableChangedWhileWaiting_CompletionUnsubscribesTheKeyItSubscribedWith()
    {
        // Arrange — another branch rewrites the correlation variable while the task runs
        var (execution, state, taskEntry) = CreateSubscribedMessageBoundary(isInterrupting: true);
        SetOrderId(state, "order-2");

        // Act
        var effects = execution.CompleteActivity("task1", taskEntry.ActivityInstanceId, new ExpandoObject());

        // Assert — order-2 may be another instance's subscription; only this host's own key is named
        Assert.AreEqual(
            new UnsubscribeMessageEffect("OrderMsg", "order-1", state.Id, taskEntry.ActivityInstanceId),
            effects.OfType<UnsubscribeMessageEffect>().Single());
        Assert.IsTrue(state.FindEntry(taskEntry.ActivityInstanceId)!.IsCompleted);
    }

    [TestMethod]
    public void BoundaryMessage_CorrelationVariableChangedWhileWaiting_FailureUnsubscribesTheKeyItSubscribedWith()
    {
        // Arrange
        var (execution, state, taskEntry) = CreateSubscribedMessageBoundary(isInterrupting: true);
        SetOrderId(state, "order-2");

        // Act
        var effects = execution.FailActivity("task1", taskEntry.ActivityInstanceId, new InvalidOperationException("boom"));

        // Assert
        Assert.AreEqual(
            new UnsubscribeMessageEffect("OrderMsg", "order-1", state.Id, taskEntry.ActivityInstanceId),
            effects.OfType<UnsubscribeMessageEffect>().Single());
        Assert.IsNotNull(state.FindEntry(taskEntry.ActivityInstanceId)!.ErrorCode);
    }

    [TestMethod]
    public void BoundaryMessage_CorrelationVariableRemovedWhileWaiting_CompletionStillUnsubscribes()
    {
        // Arrange — the cleanup used to throw: the key could not be resolved again
        var (execution, state, taskEntry) = CreateSubscribedMessageBoundary(isInterrupting: true);
        SetOrderId(state, null);

        // Act
        var effects = execution.CompleteActivity("task1", taskEntry.ActivityInstanceId, new ExpandoObject());

        // Assert
        Assert.AreEqual("order-1", effects.OfType<UnsubscribeMessageEffect>().Single().CorrelationKey);
        Assert.IsTrue(state.FindEntry(taskEntry.ActivityInstanceId)!.IsCompleted);
    }

    [TestMethod]
    public void NonInterruptingBoundaryMessage_CorrelationVariableChangedWhileWaiting_RearmsOnTheKeyItSubscribedWith()
    {
        // Arrange
        var (execution, state, taskEntry) = CreateNonInterruptingMessageBoundary();
        SetOrderId(state, "order-2");
        execution.ClearUncommittedEvents();

        // Act
        var effects = execution.HandleMessageDelivery("op-1", "bm1", taskEntry.ActivityInstanceId, new ExpandoObject());

        // Assert — the listener stays on its key and journals nothing new for it
        Assert.AreEqual("order-1", effects.OfType<SubscribeMessageEffect>().Single().CorrelationKey);
        Assert.IsFalse(execution.GetUncommittedEvents().OfType<MessageSubscribed>().Any());
        Assert.IsFalse(state.FindEntry(taskEntry.ActivityInstanceId)!.IsCompleted);
    }

    [TestMethod]
    public void BoundaryMessage_WhoseKeyDidNotResolve_FailsTheHost_AndUnsubscribesNothing()
    {
        // Arrange — no orderId: the registration fails the task, and there is no key to unsubscribe
        var boundaryMsg = new MessageBoundaryEvent("bm1", "task1", "msgDef1");
        var handler = new ScriptTask("handler1", "return 'h';");
        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryMsg, handler],
            [new("seq-bm", boundaryMsg, handler)],
            messages: [new MessageDefinition("msgDef1", "OrderMsg", "= orderId")]);

        // Act
        var effects = execution.ProcessCommands(
            [new RegisterMessageCommand(state.VariableStates.First().Id, "msgDef1", "bm1", true)],
            taskEntry.ActivityInstanceId);

        // Assert
        Assert.IsNotNull(state.FindEntry(taskEntry.ActivityInstanceId)!.ErrorCode);
        Assert.IsFalse(effects.OfType<SubscribeMessageEffect>().Any());
        Assert.IsFalse(effects.OfType<UnsubscribeMessageEffect>().Any());
        Assert.AreEqual(0, state.SubscribedMessages.Count);
    }

    [TestMethod]
    public void SubscribedMessages_OfAFinishedHost_ArePruned_AndTheInstancesOwnAreKept()
    {
        // Arrange — a finished host's key, and one hosted by the instance (a root event sub-process)
        var (execution, state, taskEntry) = CreateSubscribedMessageBoundary(isInterrupting: true);
        state.RecordSubscribedMessage(state.Id, "espStart", "Cancel", "order-1");
        execution.CompleteActivity("task1", taskEntry.ActivityInstanceId, new ExpandoObject());

        // Act
        var pruned = state.RemoveSubscribedMessagesOfFinishedHosts();

        // Assert
        Assert.AreEqual(1, pruned);
        Assert.AreEqual(state.Id, state.SubscribedMessages.Single().HostActivityInstanceId);
    }

    [TestMethod]
    public void NonInterruptingBoundaryMessage_ShouldLeaveAttachedRunningAndCloneVars()
    {
        var boundaryMsg = new MessageBoundaryEvent("bm1", "task1", "msgDef1", IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");
        var msgDef = new MessageDefinition("msgDef1", "OrderMsg", "= orderId");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryMsg, handler],
            [new("seq-bm", boundaryMsg, handler)],
            messages: [msgDef]);

        var varsId = state.VariableStates.First().Id;
        var vars = new ExpandoObject();
        ((IDictionary<string, object?>)vars)["orderId"] = "order-1";
        state.MergeState(varsId, vars);

        var deliveredVars = new ExpandoObject();
        ((IDictionary<string, object?>)deliveredVars)["payload"] = "data";

        execution.HandleMessageDelivery("bm1", taskEntry.ActivityInstanceId, deliveredVars);

        // Attached activity still active
        Assert.IsFalse(taskEntry.IsCompleted);
        Assert.IsTrue(taskEntry.IsExecuting);

        var events = execution.GetUncommittedEvents();

        // Variable scope cloned
        var cloned = events.OfType<VariableScopeCloned>().Single();
        Assert.AreEqual(taskEntry.VariablesId, cloned.SourceScopeId);

        // Boundary spawned with cloned scope
        var spawned = events.OfType<ActivitySpawned>().Single();
        Assert.AreEqual("bm1", spawned.ActivityId);
        Assert.AreEqual(cloned.NewScopeId, spawned.VariablesId);

        // Delivered variables are the boundary's result: held in its local scope (under the
        // clone) until it completes and its output mappings, if any, filter them.
        var local = events.OfType<ActivityInputScopeOpened>().Single();
        Assert.AreEqual(spawned.ActivityInstanceId, local.ActivityInstanceId);
        Assert.AreEqual("data", state.GetVariable(local.ScopeId, "payload"));
        Assert.IsNull(state.GetVariable(cloned.NewScopeId, "payload"));
    }

    // =========================================================================
    // Interrupting Boundary Signal
    // =========================================================================

    [TestMethod]
    public void InterruptingBoundarySignal_ShouldCancelAttachedAndSpawnBoundary()
    {
        var boundarySig = new SignalBoundaryEvent("bs1", "task1", "sigDef1", IsInterrupting: true);
        var handler = new ScriptTask("handler1", "return 'h';");
        var sigDef = new SignalDefinition("sigDef1", "AlertSig");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundarySig, handler],
            [new("seq-bs", boundarySig, handler)],
            signals: [sigDef]);

        execution.HandleSignalDelivery("bs1", taskEntry.ActivityInstanceId);

        var events = execution.GetUncommittedEvents();

        // Attached activity cancelled
        var cancelled = events.OfType<ActivityCancelled>().Single();
        Assert.AreEqual(taskEntry.ActivityInstanceId, cancelled.ActivityInstanceId);

        // Boundary spawned
        var spawned = events.OfType<ActivitySpawned>().Single();
        Assert.AreEqual("bs1", spawned.ActivityId);
        Assert.AreEqual("SignalBoundaryEvent", spawned.ActivityType);
    }

    [TestMethod]
    public void InterruptingBoundarySignal_ShouldSkipFiredSignalInUnsubscribe()
    {
        // Task with timer + two signal boundaries; signal 1 fires
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"));
        var boundarySig1 = new SignalBoundaryEvent("bs1", "task1", "sigDef1", IsInterrupting: true);
        var boundarySig2 = new SignalBoundaryEvent("bs2", "task1", "sigDef2", IsInterrupting: true);
        var handler1 = new ScriptTask("handler1", "return 1;");
        var handler2 = new ScriptTask("handler2", "return 2;");
        var handler3 = new ScriptTask("handler3", "return 3;");

        var sigDef1 = new SignalDefinition("sigDef1", "AlertSig");
        var sigDef2 = new SignalDefinition("sigDef2", "StopSig");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, boundarySig1, boundarySig2, handler1, handler2, handler3],
            [
                new("seq-bt", boundaryTimer, handler1),
                new("seq-bs1", boundarySig1, handler2),
                new("seq-bs2", boundarySig2, handler3)
            ],
            signals: [sigDef1, sigDef2]);

        var effects = execution.HandleSignalDelivery("bs1", taskEntry.ActivityInstanceId);

        // AlertSig (bs1) fired — should NOT be in unsubscribe
        // StopSig (bs2) should be unsubscribed
        // Timer should be unsubscribed
        var unsubSigs = effects.OfType<UnsubscribeSignalEffect>().ToList();
        Assert.AreEqual(1, unsubSigs.Count);
        Assert.AreEqual("StopSig", unsubSigs[0].SignalName);

        var unregTimers = effects.OfType<UnregisterTimerEffect>().ToList();
        Assert.AreEqual(1, unregTimers.Count);
        Assert.AreEqual("bt1", unregTimers[0].TimerActivityId);
    }

    // =========================================================================
    // Non-Interrupting Boundary Signal
    // =========================================================================

    [TestMethod]
    public void NonInterruptingBoundarySignal_ShouldLeaveAttachedRunningAndCloneVars()
    {
        var boundarySig = new SignalBoundaryEvent("bs1", "task1", "sigDef1", IsInterrupting: false);
        var handler = new ScriptTask("handler1", "return 'h';");
        var sigDef = new SignalDefinition("sigDef1", "AlertSig");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundarySig, handler],
            [new("seq-bs", boundarySig, handler)],
            signals: [sigDef]);

        execution.HandleSignalDelivery("bs1", taskEntry.ActivityInstanceId);

        // Attached still active
        Assert.IsFalse(taskEntry.IsCompleted);
        Assert.IsTrue(taskEntry.IsExecuting);

        var events = execution.GetUncommittedEvents();

        // Variable scope cloned
        var cloned = events.OfType<VariableScopeCloned>().Single();
        Assert.AreEqual(taskEntry.VariablesId, cloned.SourceScopeId);

        // Boundary spawned with cloned scope
        var spawned = events.OfType<ActivitySpawned>().Single();
        Assert.AreEqual("bs1", spawned.ActivityId);
        Assert.AreEqual(cloned.NewScopeId, spawned.VariablesId);
    }

    // =========================================================================
    // Error Boundary
    // =========================================================================

    [TestMethod]
    public void ErrorBoundary_ShouldSpawnBoundaryErrorEvent()
    {
        var task = new ScriptTask("task1", "return 1;");
        var boundaryError = new BoundaryErrorEvent("be1", "task1", "500");
        var handler = new ScriptTask("handler1", "return 'recovered';");

        var start = new StartEvent("start1");
        var end = new EndEvent("end1");

        var (execution, state, _) = CreateStartedExecution(
            [start, task, end, boundaryError, handler],
            [
                new("seq1", start, task),
                new("seq2", task, end),
                new("seq-be", boundaryError, handler)
            ]);

        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(task)])
        ]);
        var taskEntry = state.GetActiveActivities().First(e => e.ActivityId == "task1");
        execution.MarkExecuting(taskEntry.ActivityInstanceId);
        execution.ClearUncommittedEvents();

        execution.FailActivity("task1", taskEntry.ActivityInstanceId, new Exception("boom"));

        var events = execution.GetUncommittedEvents();

        // Activity failed
        var failed = events.OfType<ActivityFailed>().Single();
        Assert.AreEqual(taskEntry.ActivityInstanceId, failed.ActivityInstanceId);
        Assert.AreEqual("500", failed.ErrorCode);

        // Boundary error event spawned
        var spawned = events.OfType<ActivitySpawned>().Single();
        Assert.AreEqual("be1", spawned.ActivityId);
        Assert.AreEqual("BoundaryErrorEvent", spawned.ActivityType);
        Assert.AreEqual(taskEntry.VariablesId, spawned.VariablesId);
    }

    [TestMethod]
    public void ErrorBoundary_ShouldCancelScopeChildren()
    {
        // SubProcess with a task inside; boundary error on the subprocess
        var start = new StartEvent("start1");
        var subStart = new StartEvent("sub-start");
        var subTask = new ScriptTask("sub-task1", "return 1;");
        var subProcess = new SubProcess("sub1")
        {
            Activities = [subStart, subTask],
            SequenceFlows = [new SequenceFlow("sub-seq1", subStart, subTask)]
        };
        var boundaryError = new BoundaryErrorEvent("be1", "sub1", "500");
        var handler = new ScriptTask("handler1", "return 'recovered';");
        var end = new EndEvent("end1");

        var definition = new WorkflowDefinition
        {
            WorkflowId = "wf1",
            Activities = [start, subProcess, end, boundaryError, handler],
            SequenceFlows =
            [
                new("seq1", start, subProcess),
                new("seq2", subProcess, end),
                new("seq-be", boundaryError, handler)
            ],
            ProcessDefinitionId = "pd1"
        };

        var state = new WorkflowInstanceState();
        var execution = new WorkflowExecution(state, definition);
        execution.Start();

        // Complete start -> spawn subprocess
        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(subProcess)])
        ]);

        var subEntry = state.GetActiveActivities().First(e => e.ActivityId == "sub1");
        execution.MarkExecuting(subEntry.ActivityInstanceId);

        // Open subprocess, spawn sub-start inside
        execution.ProcessCommands(
            [new OpenSubProcessCommand(subProcess, subEntry.VariablesId)],
            subEntry.ActivityInstanceId);

        var subStartEntry = state.GetActiveActivities().First(e => e.ActivityId == "sub-start");
        execution.MarkExecuting(subStartEntry.ActivityInstanceId);
        execution.MarkCompleted(subStartEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(subStartEntry.ActivityInstanceId, "sub-start",
                [new ActivityTransition(subTask)])
        ]);

        var subTaskEntry = state.GetActiveActivities().First(e => e.ActivityId == "sub-task1");
        execution.MarkExecuting(subTaskEntry.ActivityInstanceId);
        execution.ClearUncommittedEvents();

        // Fail the inner task — boundary error handler on sub1 should fire
        execution.FailActivity("sub-task1", subTaskEntry.ActivityInstanceId, new Exception("inner error"));

        var events = execution.GetUncommittedEvents();

        // Should have spawned the boundary error event
        var spawned = events.OfType<ActivitySpawned>().Single();
        Assert.AreEqual("be1", spawned.ActivityId);
    }

    [TestMethod]
    public void ErrorBoundary_CatchAll_ShouldMatchAnyErrorCode()
    {
        var task = new ScriptTask("task1", "return 1;");
        var boundaryError = new BoundaryErrorEvent("be1", "task1", null); // catch-all
        var handler = new ScriptTask("handler1", "return 'recovered';");

        var start = new StartEvent("start1");
        var end = new EndEvent("end1");

        var (execution, state, _) = CreateStartedExecution(
            [start, task, end, boundaryError, handler],
            [
                new("seq1", start, task),
                new("seq2", task, end),
                new("seq-be", boundaryError, handler)
            ]);

        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(task)])
        ]);
        var taskEntry = state.GetActiveActivities().First(e => e.ActivityId == "task1");
        execution.MarkExecuting(taskEntry.ActivityInstanceId);
        execution.ClearUncommittedEvents();

        // Fail with a 999 error code — catch-all boundary should still handle it
        execution.FailActivity("task1", taskEntry.ActivityInstanceId,
            new Exception("any error"));

        var events = execution.GetUncommittedEvents();
        var spawned = events.OfType<ActivitySpawned>().Single();
        Assert.AreEqual("be1", spawned.ActivityId);
    }

    [TestMethod]
    public void ErrorBoundary_NoMatch_ShouldNotSpawnBoundary()
    {
        var task = new ScriptTask("task1", "return 1;");
        var boundaryError = new BoundaryErrorEvent("be1", "task1", "404"); // only matches 404
        var handler = new ScriptTask("handler1", "return 'recovered';");

        var start = new StartEvent("start1");
        var end = new EndEvent("end1");

        var (execution, state, _) = CreateStartedExecution(
            [start, task, end, boundaryError, handler],
            [
                new("seq1", start, task),
                new("seq2", task, end),
                new("seq-be", boundaryError, handler)
            ]);

        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(task)])
        ]);
        var taskEntry = state.GetActiveActivities().First(e => e.ActivityId == "task1");
        execution.MarkExecuting(taskEntry.ActivityInstanceId);
        execution.ClearUncommittedEvents();

        // Fail with 500 — no matching error boundary (only 404)
        execution.FailActivity("task1", taskEntry.ActivityInstanceId, new Exception("server error"));

        var events = execution.GetUncommittedEvents();

        // Should NOT spawn a boundary event
        Assert.AreEqual(0, events.OfType<ActivitySpawned>().Count());

        // Should have ActivityFailed only
        Assert.AreEqual(1, events.OfType<ActivityFailed>().Count());
    }

    // =========================================================================
    // Stale Guard Tests
    // =========================================================================

    [TestMethod]
    public void BoundaryTimerFired_StaleEntry_ShouldReturnEmpty()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"));
        var handler = new ScriptTask("handler1", "return 'h';");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);

        // Complete the task normally first
        execution.CompleteActivity("task1", taskEntry.ActivityInstanceId, new ExpandoObject());
        execution.ClearUncommittedEvents();

        // Now fire boundary timer (stale)
        var effects = execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);

        Assert.AreEqual(0, effects.Count);
        Assert.AreEqual(0, execution.GetUncommittedEvents().Count);
    }

    [TestMethod]
    public void BoundaryTimerFired_NonExistentEntry_ShouldReturnEmpty()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"));
        var handler = new ScriptTask("handler1", "return 'h';");

        var (execution, state, taskEntry) = CreateWithExecutingTask(
            [boundaryTimer, handler],
            [new("seq-bt", boundaryTimer, handler)]);

        // Fire with a non-existent activity instance ID
        var effects = execution.HandleTimerFired("bt1", Guid.NewGuid());

        Assert.AreEqual(0, effects.Count);
        Assert.AreEqual(0, execution.GetUncommittedEvents().Count);
    }

    // =========================================================================
    // Recursive Scope Cancellation
    // =========================================================================

    [TestMethod]
    public void InterruptingBoundary_NestedScopes_ShouldCancelRecursively()
    {
        // SubProcess with nested SubProcess inside, boundary timer on outer
        var start = new StartEvent("start1");
        var innerStart = new StartEvent("inner-start");
        var innerTask = new ScriptTask("inner-task", "return 1;");
        var innerSub = new SubProcess("inner-sub")
        {
            Activities = [innerStart, innerTask],
            SequenceFlows = [new SequenceFlow("inner-seq", innerStart, innerTask)]
        };
        var outerStart = new StartEvent("outer-start");
        var outerSub = new SubProcess("outer-sub")
        {
            Activities = [outerStart, innerSub],
            SequenceFlows = [new SequenceFlow("outer-seq", outerStart, innerSub)]
        };
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "outer-sub", new TimerDefinition(TimerType.Duration, "PT10S"));
        var handler = new ScriptTask("handler1", "return 'h';");
        var end = new EndEvent("end1");

        var definition = new WorkflowDefinition
        {
            WorkflowId = "wf1",
            Activities = [start, outerSub, end, boundaryTimer, handler],
            SequenceFlows =
            [
                new("seq1", start, outerSub),
                new("seq2", outerSub, end),
                new("seq-bt", boundaryTimer, handler)
            ],
            ProcessDefinitionId = "pd1"
        };

        var state = new WorkflowInstanceState();
        var execution = new WorkflowExecution(state, definition);
        execution.Start();

        // Complete start -> spawn outerSub
        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(outerSub)])
        ]);

        var outerEntry = state.GetActiveActivities().First(e => e.ActivityId == "outer-sub");
        execution.MarkExecuting(outerEntry.ActivityInstanceId);

        // Open outer subprocess
        execution.ProcessCommands(
            [new OpenSubProcessCommand(outerSub, outerEntry.VariablesId)],
            outerEntry.ActivityInstanceId);

        var outerStartEntry = state.GetActiveActivities().First(e => e.ActivityId == "outer-start");
        execution.MarkExecuting(outerStartEntry.ActivityInstanceId);
        execution.MarkCompleted(outerStartEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(outerStartEntry.ActivityInstanceId, "outer-start",
                [new ActivityTransition(innerSub)])
        ]);

        var innerSubEntry = state.GetActiveActivities().First(e => e.ActivityId == "inner-sub");
        execution.MarkExecuting(innerSubEntry.ActivityInstanceId);

        // Open inner subprocess
        execution.ProcessCommands(
            [new OpenSubProcessCommand(innerSub, innerSubEntry.VariablesId)],
            innerSubEntry.ActivityInstanceId);

        var innerStartEntry = state.GetActiveActivities().First(e => e.ActivityId == "inner-start");
        execution.MarkExecuting(innerStartEntry.ActivityInstanceId);
        execution.MarkCompleted(innerStartEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(innerStartEntry.ActivityInstanceId, "inner-start",
                [new ActivityTransition(innerTask)])
        ]);

        var innerTaskEntry = state.GetActiveActivities().First(e => e.ActivityId == "inner-task");
        execution.MarkExecuting(innerTaskEntry.ActivityInstanceId);
        execution.ClearUncommittedEvents();

        // Fire boundary timer on outer-sub
        execution.HandleTimerFired("bt1", outerEntry.ActivityInstanceId);

        // All three should be cancelled: outer-sub, inner-sub, inner-task
        // Plus outer-sub gets the direct cancel from the interrupting boundary
        Assert.IsTrue(outerEntry.IsCancelled);
        Assert.IsTrue(innerSubEntry.IsCancelled);
        Assert.IsTrue(innerTaskEntry.IsCancelled);

        // Boundary spawned
        var events = execution.GetUncommittedEvents();
        var spawned = events.OfType<ActivitySpawned>().Single();
        Assert.AreEqual("bt1", spawned.ActivityId);
    }

    // =========================================================================
    // Error Boundary Unsubscribe Effects
    // =========================================================================

    [TestMethod]
    public void ErrorBoundary_ShouldReturnUnsubscribeEffectsForAttachedBoundaries()
    {
        var task = new ScriptTask("task1", "return 1;");
        var boundaryError = new BoundaryErrorEvent("be1", "task1", "500");
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"));
        var handler = new ScriptTask("handler1", "return 'recovered';");
        var handler2 = new ScriptTask("handler2", "return 'timer';");

        var start = new StartEvent("start1");
        var end = new EndEvent("end1");

        var (execution, state, _) = CreateStartedExecution(
            [start, task, end, boundaryError, boundaryTimer, handler, handler2],
            [
                new("seq1", start, task),
                new("seq2", task, end),
                new("seq-be", boundaryError, handler),
                new("seq-bt", boundaryTimer, handler2)
            ]);

        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(task)])
        ]);
        var taskEntry = state.GetActiveActivities().First(e => e.ActivityId == "task1");
        execution.MarkExecuting(taskEntry.ActivityInstanceId);
        execution.ClearUncommittedEvents();

        var effects = execution.FailActivity(
            "task1", taskEntry.ActivityInstanceId, new Exception("boom"));

        // Should unsubscribe the timer boundary on the failed activity
        var unregTimer = effects.OfType<UnregisterTimerEffect>().Single();
        Assert.AreEqual("bt1", unregTimer.TimerActivityId);
    }

    // =========================================================================
    // Detached scopes of boundary branches (#861)
    // =========================================================================

    /// <summary>Fires a non-interrupting boundary whose entry runs on a detached clone.</summary>
    private static (WorkflowExecution execution, WorkflowInstanceState state, ActivityInstanceEntry boundaryEntry)
        FireNonInterruptingBoundary()
    {
        var boundaryTimer = new BoundaryTimerEvent(
            "bt1", "task1", new TimerDefinition(TimerType.Duration, "PT10S"), IsInterrupting: false);
        var (execution, state, taskEntry) = CreateWithExecutingTask([boundaryTimer], []);
        var hostVariables = new ExpandoObject();
        ((IDictionary<string, object?>)hostVariables)["x"] = 42;
        state.MergeState(taskEntry.VariablesId, hostVariables);

        execution.HandleTimerFired("bt1", taskEntry.ActivityInstanceId);

        var boundaryEntry = state.GetActiveActivities().Single(e => e.ActivityId == "bt1");
        execution.MarkExecuting(boundaryEntry.ActivityInstanceId);
        return (execution, state, boundaryEntry);
    }

    private static bool HasScope(WorkflowInstanceState state, Guid scopeId) =>
        state.VariableStates.Any(v => v.Id == scopeId);

    [TestMethod]
    public void NonInterruptingBoundary_MarksItsCloneDetached()
    {
        var (execution, state, boundaryEntry) = FireNonInterruptingBoundary();

        var cloned = execution.GetUncommittedEvents().OfType<VariableScopeCloned>().Single();
        Assert.IsTrue(cloned.Detached);
        CollectionAssert.AreEqual(new[] { boundaryEntry.VariablesId }, state.DetachedScopes.Keys.ToList());
    }

    [TestMethod]
    public void TrimEndedDetachedScopes_BranchStillActive_KeepsClone()
    {
        var (execution, state, boundaryEntry) = FireNonInterruptingBoundary();

        execution.TrimEndedDetachedScopes();

        Assert.IsTrue(HasScope(state, boundaryEntry.VariablesId));
    }

    [TestMethod]
    public void TrimEndedDetachedScopes_BranchChangedNothing_RemovesCloneOnce()
    {
        var (execution, state, boundaryEntry) = FireNonInterruptingBoundary();
        execution.MarkCompleted(boundaryEntry.ActivityInstanceId, new ExpandoObject());

        execution.TrimEndedDetachedScopes();

        Assert.IsFalse(HasScope(state, boundaryEntry.VariablesId));
        Assert.IsEmpty(state.DetachedScopes);

        // A later turn finds nothing left to remove.
        execution.ClearUncommittedEvents();
        execution.TrimEndedDetachedScopes();
        Assert.IsEmpty(execution.GetUncommittedEvents());
    }

    private static ExpandoObject Sent()
    {
        var variables = new ExpandoObject();
        ((IDictionary<string, object?>)variables)["sent"] = true;
        return variables;
    }

    private static ICollection<string> NamesIn(WorkflowInstanceState state, Guid scopeId) =>
        ((IDictionary<string, object?>)state.GetVariableState(scopeId).Variables).Keys;

    [TestMethod]
    public void TrimEndedDetachedScopes_BranchChangedVariables_KeepsOnlyThose()
    {
        var (execution, state, boundaryEntry) = FireNonInterruptingBoundary();
        state.MergeState(boundaryEntry.VariablesId, Sent());
        execution.MarkCompleted(boundaryEntry.ActivityInstanceId, new ExpandoObject());

        execution.TrimEndedDetachedScopes();

        CollectionAssert.AreEqual(new[] { "sent" }, NamesIn(state, boundaryEntry.VariablesId).ToList());
        Assert.IsEmpty(state.DetachedScopes, "A trimmed scope is not looked at again");
    }

    [TestMethod]
    public void TrimEndedDetachedScopes_SourceScopeGone_KeepsEverything()
    {
        var (execution, state, boundaryEntry) = FireNonInterruptingBoundary();
        state.MergeState(boundaryEntry.VariablesId, Sent());
        var sourceId = state.DetachedScopes[boundaryEntry.VariablesId];
        state.RemoveVariableStates([sourceId]);
        execution.MarkCompleted(boundaryEntry.ActivityInstanceId, new ExpandoObject());

        execution.TrimEndedDetachedScopes();

        CollectionAssert.AreEquivalent(new[] { "x", "sent" }, NamesIn(state, boundaryEntry.VariablesId).ToList());
        Assert.IsEmpty(state.DetachedScopes);
    }

    [TestMethod]
    public void TrimEndedDetachedScopes_FailedEntry_KeepsClone()
    {
        var (execution, state, boundaryEntry) = FireNonInterruptingBoundary();
        execution.FailActivity("bt1", boundaryEntry.ActivityInstanceId, new InvalidOperationException("boom"));

        execution.TrimEndedDetachedScopes();

        Assert.IsTrue(HasScope(state, boundaryEntry.VariablesId));
    }

    [TestMethod]
    public void TrimEndedDetachedScopes_ChildScope_KeepsCloneUntilChildIsGone()
    {
        var (execution, state, boundaryEntry) = FireNonInterruptingBoundary();
        var childId = Guid.NewGuid();
        state.AddChildVariableState(childId, boundaryEntry.VariablesId);
        execution.MarkCompleted(boundaryEntry.ActivityInstanceId, new ExpandoObject());

        execution.TrimEndedDetachedScopes();
        Assert.IsTrue(HasScope(state, boundaryEntry.VariablesId), "A child scope reads up to the clone");

        state.RemoveVariableStates([childId]);
        execution.TrimEndedDetachedScopes();
        Assert.IsFalse(HasScope(state, boundaryEntry.VariablesId));
    }

    [TestMethod]
    public void TrimEndedDetachedScopes_ConditionalWatcher_KeepsClone()
    {
        var (execution, state, boundaryEntry) = FireNonInterruptingBoundary();
        state.AddConditionalWatcher(Guid.NewGuid(), "watcher", "x > 1", boundaryEntry.VariablesId);
        execution.MarkCompleted(boundaryEntry.ActivityInstanceId, new ExpandoObject());

        execution.TrimEndedDetachedScopes();

        Assert.IsTrue(HasScope(state, boundaryEntry.VariablesId), "The watcher still evaluates against the clone");
    }

    [TestMethod]
    public void TrimEndedDetachedScopes_OpenForkInBranch_KeepsClone()
    {
        var (execution, state, boundaryEntry) = FireNonInterruptingBoundary();
        var left = new TaskActivity("left");
        execution.MarkCompleted(boundaryEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(boundaryEntry.ActivityInstanceId, "bt1",
                [new ActivityTransition(left, CloneVariables: true, Token: TokenAction.CreateNew)])
        ]);
        var leftEntry = state.GetActiveActivities().Single(e => e.ActivityId == "left");
        execution.MarkExecuting(leftEntry.ActivityInstanceId);
        execution.MarkCompleted(leftEntry.ActivityInstanceId, new ExpandoObject());

        execution.TrimEndedDetachedScopes();

        Assert.IsTrue(HasScope(state, boundaryEntry.VariablesId), "The join merges into the clone");
    }

    [TestMethod]
    public void TrimEndedDetachedScopes_GatewayClone_IsNotTouched()
    {
        var (execution, state, taskEntry) = CreateWithExecutingTask([], []);
        var left = new TaskActivity("left");
        execution.MarkCompleted(taskEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(taskEntry.ActivityInstanceId, "task1",
                [new ActivityTransition(left, CloneVariables: true, Token: TokenAction.CreateNew)])
        ]);
        var leftEntry = state.GetActiveActivities().Single(e => e.ActivityId == "left");
        execution.MarkExecuting(leftEntry.ActivityInstanceId);
        execution.MarkCompleted(leftEntry.ActivityInstanceId, new ExpandoObject());

        execution.TrimEndedDetachedScopes();

        Assert.IsTrue(HasScope(state, leftEntry.VariablesId), "A gateway branch's clone is removed by its join");
    }
}
