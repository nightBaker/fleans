using System.Dynamic;
using Fleans.Domain.Aggregates;
using Fleans.Domain.Activities;
using Fleans.Domain.Effects;
using Fleans.Domain.Events;
using Fleans.Domain.Sequences;
using Fleans.Domain.States;

namespace Fleans.Domain.Tests;

/// <summary>
/// Aggregate-level coverage for the slice #C interrupting timer event sub-process
/// runtime. The integration test in <c>EventSubProcessTimerTests</c> covers the
/// happy path end-to-end via TestCluster; these tests pin down the negative and
/// edge cases at the <see cref="WorkflowExecution"/> level so they cannot
/// silently regress.
/// </summary>
[TestClass]
public class WorkflowExecutionTimerEventSubProcessTests
{
    private static EventSubProcess BuildTimerEventSubProcess(
        string id, string duration, string timerStartId,
        TimerType timerType = TimerType.Duration, bool isInterrupting = true)
    {
        var timerStart = new TimerStartEvent(
            timerStartId, new TimerDefinition(timerType, duration));
        var handler = new ScriptTask($"{id}_handler", "// noop");
        var end = new EndEvent($"{id}_end");
        return new EventSubProcess(id)
        {
            Activities = [timerStart, handler, end],
            SequenceFlows =
            [
                new SequenceFlow($"{id}_sf1", timerStart, handler),
                new SequenceFlow($"{id}_sf2", handler, end),
            ],
            IsInterrupting = isInterrupting,
        };
    }

    private static EventSubProcess BuildErrorEventSubProcess(string id, string errorCode)
    {
        var start = new ErrorStartEvent($"{id}_errStart", errorCode);
        var handler = new ScriptTask($"{id}_handler", "// noop");
        var end = new EndEvent($"{id}_errEnd");
        return new EventSubProcess(id)
        {
            Activities = [start, handler, end],
            SequenceFlows =
            [
                new SequenceFlow($"{id}_sf1", start, handler),
                new SequenceFlow($"{id}_sf2", handler, end),
            ],
            IsInterrupting = true,
        };
    }

    private static (WorkflowExecution execution, WorkflowInstanceState state)
        CreateStarted(List<Activity> activities, List<SequenceFlow> flows)
    {
        var definition = new WorkflowDefinition
        {
            WorkflowId = "wf1",
            Activities = activities,
            SequenceFlows = flows,
            ProcessDefinitionId = "pd1",
        };
        var state = new WorkflowInstanceState();
        var execution = new WorkflowExecution(state, definition);
        execution.Start();
        return (execution, state);
    }

    [TestMethod]
    public void BuildRootScopeEntryEffects_EmitsRegisterTimer_ForRootEventSubTimer()
    {
        var start = new StartEvent("start1");
        var task = new ScriptTask("task1", "return 1;");
        var end = new EndEvent("end1");
        var esp = BuildTimerEventSubProcess("evtSub1", "PT5S", "timerStart1");

        var definition = new WorkflowDefinition
        {
            WorkflowId = "wf1",
            Activities = [start, task, end, esp],
            SequenceFlows = [new("seq1", start, task), new("seq2", task, end)],
            ProcessDefinitionId = "pd1",
        };
        var state = new WorkflowInstanceState();
        var execution = new WorkflowExecution(state, definition);
        execution.Start();
        var effects = execution.MarkExecutionStarted();

        var timerEffect = effects.OfType<RegisterTimerEffect>().Single();
        Assert.AreEqual("timerStart1", timerEffect.TimerActivityId);
        Assert.AreEqual(state.Id, timerEffect.HostActivityInstanceId,
            "Root-scope event-sub timers must use the workflow instance id as their synthetic host id");
        Assert.AreEqual(state.Id, timerEffect.WorkflowInstanceId);
        Assert.AreEqual(TimeSpan.FromSeconds(5), timerEffect.DueTime);
    }

    [TestMethod]
    public void ProcessOpenSubProcess_RegistersEventSubTimer_KeyedToSubProcessHostInstance()
    {
        var innerStart = new StartEvent("innerStart");
        var innerTask = new ScriptTask("innerTask", "return 1;");
        var innerEsp = BuildTimerEventSubProcess("innerEvtSub", "PT7S", "innerTimerStart");
        var sub1 = new SubProcess("sub1")
        {
            Activities = [innerStart, innerTask, innerEsp],
            SequenceFlows = [new SequenceFlow("inner_sf1", innerStart, innerTask)],
        };

        var start = new StartEvent("start1");
        var end = new EndEvent("end1");

        var (execution, state) = CreateStarted(
            [start, sub1, end],
            [new("seq1", start, sub1), new("seq2", sub1, end)]);

        // start -> sub1
        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(sub1)])
        ]);

        var subEntry = state.GetActiveActivities().First(e => e.ActivityId == "sub1");
        execution.MarkExecuting(subEntry.ActivityInstanceId);

        var effects = execution.ProcessCommands(
            [new OpenSubProcessCommand(sub1, subEntry.VariablesId)],
            subEntry.ActivityInstanceId);

        var timerEffect = effects.OfType<RegisterTimerEffect>().Single();
        Assert.AreEqual("innerTimerStart", timerEffect.TimerActivityId);
        Assert.AreEqual(subEntry.ActivityInstanceId, timerEffect.HostActivityInstanceId,
            "Nested event-sub timers must be keyed to the SubProcess host activity instance id");
        Assert.AreEqual(TimeSpan.FromSeconds(7), timerEffect.DueTime);
    }

    [TestMethod]
    public void HandleTimerFired_ActivatesEventSubProcess_AndCancelsSiblings_AtRoot()
    {
        var start = new StartEvent("start1");
        var task = new ScriptTask("task1", "return 1;");
        var end = new EndEvent("end1");
        var esp = BuildTimerEventSubProcess("evtSub1", "PT5S", "timerStart1");

        var (execution, state) = CreateStarted(
            [start, task, end, esp],
            [new("seq1", start, task), new("seq2", task, end)]);

        // start -> task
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

        var effects = execution.HandleTimerFired("timerStart1", state.Id);

        // Task should be cancelled
        var events = execution.GetUncommittedEvents();
        var cancelled = events.OfType<ActivityCancelled>().ToList();
        Assert.IsTrue(cancelled.Any(c => c.ActivityInstanceId == taskEntry.ActivityInstanceId),
            "Sibling task must be cancelled by the interrupting timer event sub-process");

        // Event sub-process host spawned
        var spawned = events.OfType<ActivitySpawned>().ToList();
        var espSpawn = spawned.Single(s => s.ActivityId == "evtSub1");
        Assert.AreEqual(nameof(EventSubProcess), espSpawn.ActivityType);
        Assert.IsNull(espSpawn.ScopeId);

        // TimerStartEvent spawned inside the ESP scope
        var timerStartSpawn = spawned.Single(s => s.ActivityId == "timerStart1");
        Assert.AreEqual(espSpawn.ActivityInstanceId, timerStartSpawn.ScopeId);

        // Effects should not contain a self-unregister for the timer that just fired
        // (the firing grain deactivates itself).
        Assert.IsFalse(effects.OfType<UnregisterTimerEffect>()
                .Any(u => u.TimerActivityId == "timerStart1"),
            "The firing timer must not be in the peer-unregister list");
    }

    [TestMethod]
    public void HandleTimerFired_InterruptingCycleTimer_FiresButDoesNotReRegister()
    {
        var start = new StartEvent("start1");
        var task = new ScriptTask("task1", "return 1;");
        var end = new EndEvent("end1");
        var esp = BuildTimerEventSubProcess(
            "evtSub1", "R/PT10S", "timerStart1", TimerType.Cycle);

        var (execution, state) = CreateStarted(
            [start, task, end, esp],
            [new("seq1", start, task), new("seq2", task, end)]);

        // Drive into running task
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

        // Interrupting cycle timer fires successfully (no longer throws)
        var effects = execution.HandleTimerFired("timerStart1", state.Id);

        // ESP handler is spawned
        Assert.IsTrue(state.Entries.Any(e => e.ActivityId == "evtSub1"),
            "EventSubProcess host should be spawned");

        // Interrupting ESP does not re-register cycle timer (peer listeners unregistered)
        Assert.IsFalse(effects.Any(e => e is RegisterTimerEffect),
            "Interrupting cycle timer should not produce a re-registration effect");
    }

    [TestMethod]
    public void HandleTimerFired_NonInterruptingBoundedCycle_StopsAfterItsRepetitions()
    {
        // #1136: the remaining repetitions are tracked in state, not re-read from the definition.
        var start = new StartEvent("start1");
        var task = new TaskActivity("task1");
        var end = new EndEvent("end1");
        var esp = BuildTimerEventSubProcess(
            "evtSub1", "R2/PT1H", "timerStart1", TimerType.Cycle, isInterrupting: false);

        var (execution, state) = CreateStarted(
            [start, task, end, esp],
            [new("seq1", start, task), new("seq2", task, end)]);

        var first = execution.HandleTimerFired("timerStart1", state.Id);
        Assert.AreEqual(1, first.OfType<RegisterTimerEffect>().Count(r => r.TimerActivityId == "timerStart1"),
            "R2: the first fire re-arms the one repetition left");
        Assert.AreEqual(1, state.GetTimerCycleState(state.Id, "timerStart1")!.ParseCycle().RepeatCount,
            "one repetition is left in state");

        var second = execution.HandleTimerFired("timerStart1", state.Id);
        Assert.IsFalse(second.OfType<RegisterTimerEffect>().Any(),
            "R2: the second fire is the last, nothing is re-armed");
        Assert.IsTrue(state.GetTimerCycleState(state.Id, "timerStart1")!.IsExhaustedCycle(),
            "a spent cycle stays marked until its scope closes");
        Assert.AreEqual(2, state.Entries.Count(e => e.ActivityId == "evtSub1"),
            "the handler ran once per fire");

        // A late tick (the reminder's removal failed) neither runs the handler nor restarts the count.
        Assert.IsTrue(execution.IsTimerFireStale("timerStart1", state.Id));
        var late = execution.HandleTimerFired("timerStart1", state.Id);
        Assert.AreEqual(0, late.Count, "a spent cycle re-arms nothing");
        Assert.AreEqual(2, state.Entries.Count(e => e.ActivityId == "evtSub1"),
            "a late tick runs no third handler");
    }

    [TestMethod]
    public void FailedSubProcess_ClearsEventSubCycleTracking_WhenTheScopeCloses()
    {
        var innerStart = new StartEvent("innerStart");
        var innerTask = new TaskActivity("innerTask");
        var innerEnd = new EndEvent("innerEnd");
        var innerEsp = BuildTimerEventSubProcess(
            "innerEvtSub", "R3/PT1H", "innerTimerStart", TimerType.Cycle, isInterrupting: false);
        var sub1 = new SubProcess("sub1")
        {
            Activities = [innerStart, innerTask, innerEnd, innerEsp],
            SequenceFlows =
            [
                new SequenceFlow("inner_sf1", innerStart, innerTask),
                new SequenceFlow("inner_sf2", innerTask, innerEnd),
            ],
        };
        var start = new StartEvent("start1");
        var end = new EndEvent("end1");

        var (execution, state) = CreateStarted(
            [start, sub1, end],
            [new("seq1", start, sub1), new("seq2", sub1, end)]);
        execution.MarkExecutionStarted();

        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(sub1)])
        ]);
        var subEntry = state.GetActiveActivities().First(e => e.ActivityId == "sub1");
        execution.MarkExecuting(subEntry.ActivityInstanceId);
        execution.ProcessCommands(
            [new OpenSubProcessCommand(sub1, subEntry.VariablesId)],
            subEntry.ActivityInstanceId);

        var innerStartEntry = state.GetActiveActivities().First(e => e.ActivityId == "innerStart");
        execution.MarkExecuting(innerStartEntry.ActivityInstanceId);
        execution.MarkCompleted(innerStartEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(innerStartEntry.ActivityInstanceId, "innerStart",
                [new ActivityTransition(innerTask)])
        ]);

        execution.HandleTimerFired("innerTimerStart", subEntry.ActivityInstanceId);
        Assert.IsNotNull(state.GetTimerCycleState(subEntry.ActivityInstanceId, "innerTimerStart"));

        // The reminder handler runs to its end, then the main path fails with nothing to catch it.
        var handlerActivities = innerEsp.Activities;
        void Complete(string activityId, Activity? next)
        {
            var entry = state.GetActiveActivities().First(e => e.ActivityId == activityId);
            execution.MarkExecuting(entry.ActivityInstanceId);
            execution.MarkCompleted(entry.ActivityInstanceId, new ExpandoObject());
            if (next is not null)
                execution.ResolveTransitions(
                [
                    new CompletedActivityTransitions(entry.ActivityInstanceId, activityId,
                        [new ActivityTransition(next)])
                ]);
        }
        Complete("innerTimerStart", handlerActivities[1]);
        Complete("innerEvtSub_handler", handlerActivities[2]);
        Complete("innerEvtSub_end", null);
        execution.CompleteFinishedSubProcessScopes();
        Assert.IsFalse(state.GetActiveActivities().Any(e => e.ActivityId == "innerEvtSub"), "the handler finished");

        var innerTaskEntry = state.GetActiveActivities().First(e => e.ActivityId == "innerTask");
        execution.MarkExecuting(innerTaskEntry.ActivityInstanceId);
        var effects = new List<IInfrastructureEffect>(execution.FailActivity(
            "innerTask", innerTaskEntry.ActivityInstanceId, new InvalidOperationException("boom")));
        effects.AddRange(execution.CompleteFinishedSubProcessScopes().Effects);

        Assert.IsTrue(state.FindEntry(subEntry.ActivityInstanceId)!.IsCompleted, "the sub-process failed");
        Assert.IsTrue(effects.OfType<UnregisterTimerEffect>().Any(u =>
            u.TimerActivityId == "innerTimerStart" && u.HostActivityInstanceId == subEntry.ActivityInstanceId));
        Assert.IsNull(state.GetTimerCycleState(subEntry.ActivityInstanceId, "innerTimerStart"),
            "a failed scope leaves no cycle tracking behind");
    }

    [TestMethod]
    public void HandleTimerFired_NonInterruptingBoundedCycle_InSubProcess_CountsPerSubProcessInstance()
    {
        var innerStart = new StartEvent("innerStart");
        var innerTask = new TaskActivity("innerTask");
        var innerEnd = new EndEvent("innerEnd");
        var innerEsp = BuildTimerEventSubProcess(
            "innerEvtSub", "R2/PT1H", "innerTimerStart", TimerType.Cycle, isInterrupting: false);
        var sub1 = new SubProcess("sub1")
        {
            Activities = [innerStart, innerTask, innerEnd, innerEsp],
            SequenceFlows =
            [
                new SequenceFlow("inner_sf1", innerStart, innerTask),
                new SequenceFlow("inner_sf2", innerTask, innerEnd),
            ],
        };
        var start = new StartEvent("start1");
        var end = new EndEvent("end1");

        var (execution, state) = CreateStarted(
            [start, sub1, end],
            [new("seq1", start, sub1), new("seq2", sub1, end)]);

        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(sub1)])
        ]);
        var subEntry = state.GetActiveActivities().First(e => e.ActivityId == "sub1");
        execution.MarkExecuting(subEntry.ActivityInstanceId);
        execution.ProcessCommands(
            [new OpenSubProcessCommand(sub1, subEntry.VariablesId)],
            subEntry.ActivityInstanceId);

        var first = execution.HandleTimerFired("innerTimerStart", subEntry.ActivityInstanceId);
        Assert.IsTrue(first.OfType<RegisterTimerEffect>().Any(r =>
            r.TimerActivityId == "innerTimerStart" && r.HostActivityInstanceId == subEntry.ActivityInstanceId));
        Assert.AreEqual(1, state.GetTimerCycleState(subEntry.ActivityInstanceId, "innerTimerStart")!
            .ParseCycle().RepeatCount, "the count is keyed by the sub-process instance");
        Assert.IsNull(state.GetTimerCycleState(state.Id, "innerTimerStart"));

        var second = execution.HandleTimerFired("innerTimerStart", subEntry.ActivityInstanceId);
        Assert.IsFalse(second.OfType<RegisterTimerEffect>().Any(),
            "R2: the second fire is the last, nothing is re-armed");
        Assert.IsTrue(state.GetTimerCycleState(subEntry.ActivityInstanceId, "innerTimerStart")!.IsExhaustedCycle());
    }

    [TestMethod]
    public void HandleTimerFired_NonInterruptingInfiniteCycle_KeepsReArming_AndIgnoresARedeliveredTick()
    {
        var start = new StartEvent("start1");
        var task = new TaskActivity("task1");
        var end = new EndEvent("end1");
        var esp = BuildTimerEventSubProcess(
            "evtSub1", "R/PT1H", "timerStart1", TimerType.Cycle, isInterrupting: false);

        var (execution, state) = CreateStarted(
            [start, task, end, esp],
            [new("seq1", start, task), new("seq2", task, end)]);
        execution.ClearUncommittedEvents();

        var due = DateTimeOffset.UtcNow;
        for (var i = 0; i < 3; i++)
            Assert.IsTrue(execution.HandleTimerFired("timerStart1", state.Id, due.AddHours(i)).OfType<RegisterTimerEffect>().Any(),
                "R/: every fire re-arms");
        var handlers = state.GetActiveActivities().Count(e => e.ActivityId == "evtSub1");

        // The last repetition's tick again (its reply was lost): re-armed, not fired (#1137).
        var redelivered = execution.HandleTimerFired("timerStart1", state.Id, due.AddHours(2));

        Assert.AreEqual(3, handlers, "R/: one handler per fire");
        Assert.AreEqual(TimeSpan.FromHours(1), redelivered.OfType<RegisterTimerEffect>().Single().DueTime);
        Assert.AreEqual(handlers, state.GetActiveActivities().Count(e => e.ActivityId == "evtSub1"),
            "a redelivered tick spawns no handler");
        Assert.AreEqual("R/PT1H", state.GetTimerCycleState(state.Id, "timerStart1")!.Expression,
            "an infinite cycle keeps no count, only the fired tick's due time");
    }

    [TestMethod]
    public void CancelInstance_ClearsEventSubCycleTracking_WhenTheScopeCloses()
    {
        var start = new StartEvent("start1");
        var task = new TaskActivity("task1");
        var end = new EndEvent("end1");
        var esp = BuildTimerEventSubProcess(
            "evtSub1", "R3/PT1H", "timerStart1", TimerType.Cycle, isInterrupting: false);

        var (execution, state) = CreateStarted(
            [start, task, end, esp],
            [new("seq1", start, task), new("seq2", task, end)]);

        execution.MarkExecutionStarted();
        execution.HandleTimerFired("timerStart1", state.Id);
        Assert.AreEqual(2, state.GetTimerCycleState(state.Id, "timerStart1")!.ParseCycle().RepeatCount,
            "R3: two repetitions are left after the first fire");

        var effects = execution.CancelInstance("stop");

        Assert.IsTrue(effects.OfType<UnregisterTimerEffect>().Any(u =>
            u.TimerActivityId == "timerStart1" && u.HostActivityInstanceId == state.Id));
        Assert.IsNull(state.GetTimerCycleState(state.Id, "timerStart1"),
            "a closed scope leaves no cycle tracking behind");
    }

    [TestMethod]
    public void CompleteFinishedSubProcessScopes_UnregistersEventSubTimer_OnSubProcessCompletion()
    {
        var innerStart = new StartEvent("innerStart");
        var innerTask = new ScriptTask("innerTask", "return 1;");
        var innerEnd = new EndEvent("innerEnd");
        var innerEsp = BuildTimerEventSubProcess("innerEvtSub", "PT7S", "innerTimerStart");
        var sub1 = new SubProcess("sub1")
        {
            Activities = [innerStart, innerTask, innerEnd, innerEsp],
            SequenceFlows =
            [
                new SequenceFlow("inner_sf1", innerStart, innerTask),
                new SequenceFlow("inner_sf2", innerTask, innerEnd),
            ],
        };

        var start = new StartEvent("start1");
        var end = new EndEvent("end1");

        var (execution, state) = CreateStarted(
            [start, sub1, end],
            [new("seq1", start, sub1), new("seq2", sub1, end)]);

        // start -> sub1
        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(sub1)])
        ]);

        var subEntry = state.GetActiveActivities().First(e => e.ActivityId == "sub1");
        execution.MarkExecuting(subEntry.ActivityInstanceId);
        execution.ProcessCommands(
            [new OpenSubProcessCommand(sub1, subEntry.VariablesId)],
            subEntry.ActivityInstanceId);

        // Drive innerStart -> innerTask -> innerEnd to drain the SubProcess scope
        var innerStartEntry = state.GetActiveActivities().First(e => e.ActivityId == "innerStart");
        execution.MarkExecuting(innerStartEntry.ActivityInstanceId);
        execution.MarkCompleted(innerStartEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(innerStartEntry.ActivityInstanceId, "innerStart",
                [new ActivityTransition(innerTask)])
        ]);

        var innerTaskEntry = state.GetActiveActivities().First(e => e.ActivityId == "innerTask");
        execution.MarkExecuting(innerTaskEntry.ActivityInstanceId);
        execution.MarkCompleted(innerTaskEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(innerTaskEntry.ActivityInstanceId, "innerTask",
                [new ActivityTransition(innerEnd)])
        ]);

        var innerEndEntry = state.GetActiveActivities().First(e => e.ActivityId == "innerEnd");
        execution.MarkExecuting(innerEndEntry.ActivityInstanceId);
        execution.MarkCompleted(innerEndEntry.ActivityInstanceId, new ExpandoObject());

        execution.ClearUncommittedEvents();

        var (effects, completedHostIds, _) = execution.CompleteFinishedSubProcessScopes();

        Assert.IsTrue(completedHostIds.Contains(subEntry.ActivityInstanceId),
            "SubProcess host should be marked completed");

        var unregister = effects.OfType<UnregisterTimerEffect>().ToList();
        Assert.IsTrue(unregister.Any(u =>
                u.TimerActivityId == "innerTimerStart"
                && u.HostActivityInstanceId == subEntry.ActivityInstanceId),
            "SubProcess completion must unregister its event-sub timer keyed to the SubProcess host instance");
    }

    [TestMethod]
    public void FailActivity_ErrorEventSubProcess_UnregistersPeerEventSubTimer_AtRoot()
    {
        var start = new StartEvent("start1");
        var task = new ScriptTask("task1", "throw new Exception();");
        var end = new EndEvent("end1");
        var errorEsp = BuildErrorEventSubProcess("errEvtSub", "500");
        var timerEsp = BuildTimerEventSubProcess("timerEvtSub", "PT5S", "peerTimerStart");

        var (execution, state) = CreateStarted(
            [start, task, end, errorEsp, timerEsp],
            [new("seq1", start, task), new("seq2", task, end)]);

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

        // Error ESP should be spawned
        var spawned = execution.GetUncommittedEvents().OfType<ActivitySpawned>().ToList();
        Assert.IsTrue(spawned.Any(s => s.ActivityId == "errEvtSub"));

        // Peer timer event-sub timer must be unregistered
        var unregister = effects.OfType<UnregisterTimerEffect>().ToList();
        Assert.IsTrue(unregister.Any(u =>
                u.TimerActivityId == "peerTimerStart"
                && u.HostActivityInstanceId == state.Id),
            "When the error event-sub fires it must unregister peer timer event-sub listeners on the same scope");
    }

    [TestMethod]
    public void FailActivity_OnRootListenerHost_FailsInstanceAndCancelsActives()
    {
        // A root-scope event-sub listener is registered with the instance id as its host,
        // so a registration failure has no activity entry to fail — it fails the instance.
        var start = new StartEvent("start1");
        var wait = new TaskActivity("wait1");
        var end = new EndEvent("end1");
        var esp = BuildTimerEventSubProcess("evtSub1", "PT5S", "timerStart1");
        var other = BuildTimerEventSubProcess("evtSub2", "PT9S", "timerStart2");
        var (execution, state) = CreateStarted(
            [start, wait, end, esp, other],
            [new("seq1", start, wait), new("seq2", wait, end)]);
        execution.MarkExecutionStarted();

        var startEntry = state.Entries.First();
        execution.MarkExecuting(startEntry.ActivityInstanceId);
        execution.MarkCompleted(startEntry.ActivityInstanceId, new ExpandoObject());
        execution.ResolveTransitions(
        [
            new CompletedActivityTransitions(startEntry.ActivityInstanceId, "start1",
                [new ActivityTransition(wait)])
        ]);
        var waitEntry = state.GetActiveActivities().Single(e => e.ActivityId == "wait1");

        var effects = execution.FailActivity("timerStart1", state.Id, new InvalidOperationException("boom"));

        var failed = execution.GetUncommittedEvents().OfType<WorkflowFailed>().Single();
        Assert.AreEqual("timerStart1", failed.FailedActivityId);
        Assert.AreEqual("boom", failed.ErrorMessage);
        Assert.IsTrue(state.IsFailed);
        Assert.IsTrue(state.FindEntry(waitEntry.ActivityInstanceId)!.IsCancelled);
        var unregistered = effects.OfType<UnregisterTimerEffect>().Select(e => e.TimerActivityId).ToList();
        CollectionAssert.AreEqual(new List<string> { "timerStart2" }, unregistered,
            "Other root listeners are unregistered; the failed one never registered");

        // A repeat on the now-terminal instance is a no-op.
        Assert.AreEqual(0, execution.FailActivity("timerStart1", state.Id, new InvalidOperationException("boom")).Count);
    }
}
