using Fleans.Domain.States;
using Fleans.Application.Grains;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;
using System.Dynamic;

namespace Fleans.Application.Tests;

/// <summary>
/// Patterns enterprise processes lean on that no other test pins: a saga rolled back from an error
/// event sub-process, a rollback that itself fails, repeating reminders, an at-least-once timer
/// tick, and a non-interrupting boundary that receives more than one message. A test marked
/// <c>Ignore("Blocked by #NNN")</c> fails on the engine as it is, until that issue is fixed.
/// </summary>
[TestClass]
public class EnterprisePatternTests : WorkflowTestBase
{
    private static ScriptTask AutoTask(string id) => new(id, "PASS", "csharp");

    // ---------- Saga: compensation triggered from an error event sub-process ----------

    /// <summary>
    /// start → book (compensable) → charge (fails) → end, with an interrupting error event
    /// sub-process whose handler is <paramref name="compensationTrigger"/> (+ an end event after a throw).
    /// </summary>
    private static WorkflowDefinition SagaWorkflow(Activity compensationTrigger, bool rollbackFails = false)
    {
        var start = new StartEvent("start");
        var book = AutoTask("book");
        var cancelBooking = new ScriptTask("cancelBooking", rollbackFails ? "FAIL" : "PASS", "csharp");
        var charge = new ScriptTask("charge", "FAIL", "csharp");
        var end = new EndEvent("end");

        var errStart = new ErrorStartEvent("errStart", null);
        var espActivities = new List<Activity> { errStart, compensationTrigger };
        var espFlows = new List<SequenceFlow> { new("esp_f1", errStart, compensationTrigger) };
        if (compensationTrigger is not CompensationEndEvent)
        {
            var errEnd = new EndEvent("errEnd");
            espActivities.Add(errEnd);
            espFlows.Add(new SequenceFlow("esp_f2", compensationTrigger, errEnd));
        }

        return new WorkflowDefinition
        {
            WorkflowId = "saga-from-error-esp",
            Activities =
            [
                start, book, charge, end,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"), cancelBooking,
                new EventSubProcess("rollback")
                {
                    Activities = espActivities,
                    SequenceFlows = espFlows,
                    IsInterrupting = true
                }
            ],
            SequenceFlows =
            [
                new("f1", start, book),
                new("f2", book, charge),
                new("f3", charge, end)
            ]
        };
    }

    [TestMethod]
    public async Task CompensationThrow_InsideAnErrorEventSubProcess_CompensatesTheEnclosingScope()
    {
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(SagaWorkflow(new CompensationIntermediateThrowEvent("undo", null)));

        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "undo"), "the throw ran");
        Assert.IsTrue(
            snapshot.CompletedActivities.Any(a => a.ActivityId == "cancelBooking" && a.ErrorState is null),
            "the booking completed before the failure, so the rollback must run its compensation handler");
    }

    [TestMethod]
    public async Task CompensationEnd_InsideAnErrorEventSubProcess_CompensatesTheEnclosingScope()
    {
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(SagaWorkflow(new CompensationEndEvent("undo")));

        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(
            snapshot.CompletedActivities.Any(a => a.ActivityId == "cancelBooking" && a.ErrorState is null),
            "the booking completed before the failure, so the rollback must run its compensation handler");
    }

    [TestMethod]
    public async Task CompensationEnd_InsideASubProcess_CompensatesAndClosesTheSubProcess()
    {
        // start → order( subStart → book → undo (compensation end) ) → after → end
        var start = new StartEvent("start");
        var subStart = new StartEvent("subStart");
        var book = AutoTask("book");
        var undo = new CompensationEndEvent("undo");
        var order = new SubProcess("order")
        {
            Activities =
            [
                subStart, book, undo,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"), AutoTask("cancelBooking")
            ],
            SequenceFlows = [new("s1", subStart, book), new("s2", book, undo)]
        };
        var after = AutoTask("after");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "compensation-end-in-subprocess",
            Activities = [start, order, after, end],
            SequenceFlows = [new("f1", start, order), new("f2", order, after), new("f3", after, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "cancelBooking" && a.ErrorState is null),
            "the compensation end event runs the handler");
        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "after"),
            "the sub-process closes after the walk and the flow goes on");
    }

    [TestMethod]
    public async Task CompensationThrow_InsideAnErrorEventSubProcessOfASubProcess_CompensatesOnlyThatSubProcess()
    {
        // start → outerBook (compensable) → order( subStart → book (compensable) → charge (fails) ) → after → end
        // The sub-process's error event sub-process throws compensation: only "book" is its to undo.
        var start = new StartEvent("start");
        var outerBook = AutoTask("outerBook");
        var subStart = new StartEvent("subStart");
        var book = AutoTask("book");
        var charge = new ScriptTask("charge", "FAIL", "csharp");
        var subEnd = new EndEvent("subEnd");
        var errStart = new ErrorStartEvent("errStart", null);
        var undo = new CompensationIntermediateThrowEvent("undo", null);
        var errEnd = new EndEvent("errEnd");
        var order = new SubProcess("order")
        {
            Activities =
            [
                subStart, book, charge, subEnd,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"), AutoTask("cancelBooking"),
                new EventSubProcess("rollback")
                {
                    Activities = [errStart, undo, errEnd],
                    SequenceFlows = [new("e1", errStart, undo), new("e2", undo, errEnd)],
                    IsInterrupting = true
                }
            ],
            SequenceFlows = [new("s1", subStart, book), new("s2", book, charge), new("s3", charge, subEnd)]
        };
        var after = AutoTask("after");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "saga-in-subprocess",
            Activities =
            [
                start, outerBook, order, after, end,
                new CompensationBoundaryEvent("cbOuter", "outerBook", "cancelOuter"), AutoTask("cancelOuter")
            ],
            SequenceFlows =
            [
                new("f1", start, outerBook), new("f2", outerBook, order),
                new("f3", order, after), new("f4", after, end)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "cancelBooking" && a.ErrorState is null),
            "the sub-process's own completed step is compensated");
        Assert.IsFalse(snapshot.CompletedActivities.Any(a => a.ActivityId == "cancelOuter"),
            "a step of the process around the sub-process is not this walk's to undo");
        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "after"),
            "the handled failure lets the flow go on after the sub-process");
    }

    [TestMethod]
    public async Task TwoCompensationThrowers_InOneScope_CompensateOnce_AndBothComplete()
    {
        var start = new StartEvent("start");
        var book = AutoTask("book");
        var fork = new ParallelGateway("fork", IsFork: true);
        var undo1 = new CompensationIntermediateThrowEvent("undo1", null);
        var undo2 = new CompensationIntermediateThrowEvent("undo2", null);
        var end1 = new EndEvent("end1");
        var end2 = new EndEvent("end2");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "two-compensation-throwers",
            Activities =
            [
                start, book, fork, undo1, undo2, end1, end2,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"), AutoTask("cancelBooking")
            ],
            SequenceFlows =
            [
                new("f1", start, book), new("f2", book, fork),
                new("f3", fork, undo1), new("f4", fork, undo2),
                new("f5", undo1, end1), new("f6", undo2, end2)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.AreEqual(1, snapshot.CompletedActivities.Count(a => a.ActivityId == "cancelBooking"),
            "the booking is cancelled once");
    }

    [TestMethod]
    public async Task TwoCompensationThrowers_InOneScope_FailingHandler_FailsBoth_AndRunsOnce()
    {
        var start = new StartEvent("start");
        var book = AutoTask("book");
        var fork = new ParallelGateway("fork", IsFork: true);
        var undo1 = new CompensationIntermediateThrowEvent("undo1", null);
        var undo2 = new CompensationIntermediateThrowEvent("undo2", null);
        var end1 = new EndEvent("end1");
        var end2 = new EndEvent("end2");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "two-compensation-throwers-failing",
            Activities =
            [
                start, book, fork, undo1, undo2, end1, end2,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp")
            ],
            SequenceFlows =
            [
                new("f1", start, book), new("f2", book, fork),
                new("f3", fork, undo1), new("f4", fork, undo2),
                new("f5", undo1, end1), new("f6", undo2, end2)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed, "the rollback failed, so the instance fails");
        Assert.AreEqual(1, snapshot.CompletedActivities.Count(a => a.ActivityId == "cancelBooking"),
            "the waiting throw does not run the failed handler again");
        Assert.AreEqual(0, snapshot.ActiveActivities.Count, "no thrower is left waiting");
        Assert.IsFalse(snapshot.CompletedActivityIds.Contains("end1") || snapshot.CompletedActivityIds.Contains("end2"),
            "neither thrower moves on past a failed compensation");
    }

    [TestMethod]
    public async Task TwoTargetedCompensationThrowers_OneHandlerFails_TheOtherActivityIsStillCompensated()
    {
        var start = new StartEvent("start");
        var book = AutoTask("book");
        var pay = AutoTask("pay");
        var fork = new ParallelGateway("fork", IsFork: true);
        var undoBook = new CompensationIntermediateThrowEvent("undoBook", "book");
        var undoPay = new CompensationIntermediateThrowEvent("undoPay", "pay");
        var end1 = new EndEvent("end1");
        var end2 = new EndEvent("end2");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "two-targeted-compensation-throwers",
            Activities =
            [
                start, book, pay, fork, undoBook, undoPay, end1, end2,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp"),
                new CompensationBoundaryEvent("cbPay", "pay", "refund"), AutoTask("refund")
            ],
            SequenceFlows =
            [
                new("f1", start, book), new("f2", book, pay), new("f3", pay, fork),
                new("f4", fork, undoBook), new("f5", fork, undoPay),
                new("f6", undoBook, end1), new("f7", undoPay, end2)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.AreEqual(1, snapshot.CompletedActivities.Count(a => a.ActivityId == "refund" && !a.IsCancelled),
            "the payment is refunded although the booking's rollback failed");
        CollectionAssert.Contains(snapshot.CompletedActivityIds, "end2", "the payment branch goes on");
        CollectionAssert.DoesNotContain(snapshot.CompletedActivityIds, "end1", "the booking branch stops at its failure");
        Assert.AreEqual(1, snapshot.CompletedActivities.Count(a => a.ActivityId == "cancelBooking"),
            "the failed handler is not run again for the payment's throw");
    }

    [TestMethod]
    public async Task TransactionCancelled_WhileACompensationThrowRuns_StillCompensatesAndTakesTheCancelBoundary()
    {
        // tx: start → book → fork → undo (throw) → undoEnd
        //                         → decide → cancelEnd
        var txStart = new StartEvent("txStart");
        var book = AutoTask("book");
        var fork = new ParallelGateway("fork", IsFork: true);
        var undo = new CompensationIntermediateThrowEvent("undo", null);
        var undoEnd = new EndEvent("undoEnd");
        var decide = new TaskActivity("decide");
        var cancelEnd = new CancelEndEvent("cancelEnd");
        var tx = new Transaction("tx")
        {
            Activities =
            [
                txStart, book, fork, undo, undoEnd, decide, cancelEnd,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"), new TaskActivity("cancelBooking")
            ],
            SequenceFlows =
            [
                new("t1", txStart, book), new("t2", book, fork),
                new("t3", fork, undo), new("t4", undo, undoEnd),
                new("t5", fork, decide), new("t6", decide, cancelEnd)
            ]
        };
        var start = new StartEvent("start");
        var cancelBoundary = new CancelBoundaryEvent("cbTx", "tx");
        var recovery = AutoTask("recovery");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "tx-cancel-during-compensation-throw",
            Activities = [start, tx, cancelBoundary, recovery, end],
            SequenceFlows = [new("f1", start, tx), new("f2", cancelBoundary, recovery), new("f3", recovery, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = grain.GetPrimaryKey();
        await grain.StartWorkflow(workflow);
        await WaitForCondition(instanceId,
            s => s.ActiveActivityIds.Contains("cancelBooking") && s.ActiveActivityIds.Contains("decide"));

        // The cancel end event is reached while the throw's handler still waits.
        await grain.CompleteActivity("decide", new ExpandoObject());
        await WaitForCondition(instanceId,
            s => s.ActiveActivityIds.Contains("cancelBooking")
                 && s.CompletedActivities.Any(a => a.ActivityId == "cancelBooking" && a.IsCancelled));
        await grain.CompleteActivity("cancelBooking", new ExpandoObject());
        var snapshot = await WaitForCondition(instanceId, s => s.IsCompleted);

        Assert.IsFalse(snapshot.IsFailed);
        Assert.AreEqual(1, snapshot.CompletedActivities.Count(a => a.ActivityId == "cancelBooking" && !a.IsCancelled),
            "the transaction's cancel walk compensates the booking");
        CollectionAssert.Contains(snapshot.CompletedActivityIds, "recovery", "the cancel boundary is taken");
        CollectionAssert.DoesNotContain(snapshot.CompletedActivityIds, "undoEnd", "the cancelled throw does not go on");
        Assert.AreEqual(TransactionOutcome.Cancelled, (await grain.GetTransactionOutcomes()).Values.Single().Outcome);
    }

    // ---------- A compensation handler that fails ----------

    [TestMethod]
    public async Task FailedCompensationHandler_FailsTheInstance()
    {
        var start = new StartEvent("start");
        var book = AutoTask("book");
        var undo = new CompensationIntermediateThrowEvent("undo", null);
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback",
            Activities =
            [
                start, book, undo, end,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp")
            ],
            SequenceFlows = [new("f1", start, book), new("f2", book, undo), new("f3", undo, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed,
            "a rollback that failed left the booking in place: the instance must end as failed, not as completed");
    }

    [TestMethod]
    public async Task FailedCompensationHandler_DoesNotEndTheInstance_WhileAnotherBranchIsActive()
    {
        var start = new StartEvent("start");
        var book = AutoTask("book");
        var fork = new ParallelGateway("fork", IsFork: true);
        var undo = new CompensationIntermediateThrowEvent("undo", null);
        var undoEnd = new EndEvent("undoEnd");
        var review = new TaskActivity("review");
        var reviewEnd = new EndEvent("reviewEnd");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback-parallel",
            Activities =
            [
                start, book, fork, undo, undoEnd, review, reviewEnd,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp")
            ],
            SequenceFlows =
            [
                new("f1", start, book), new("f2", book, fork),
                new("f3", fork, undo), new("f4", undo, undoEnd),
                new("f5", fork, review), new("f6", review, reviewEnd)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(),
            s => s.CompletedActivities.Any(a => a.ActivityId == "cancelBooking"));

        Assert.IsFalse(snapshot.IsCompleted && snapshot.ActiveActivities.Count > 0,
            "an instance must not be terminal while 'review' is still active");
    }

    [TestMethod]
    public async Task FailedCompensationHandler_OfACompensationEndEvent_FailsTheInstance()
    {
        var start = new StartEvent("start");
        var book = AutoTask("book");
        var undo = new CompensationEndEvent("undo", null);
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback-at-end",
            Activities =
            [
                start, book, undo,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp")
            ],
            SequenceFlows = [new("f1", start, book), new("f2", book, undo)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed, "an end event whose compensation failed does not complete the instance");
    }

    [TestMethod]
    public async Task FailedCompensationHandler_InAChildProcess_FailsTheCallActivityOfItsParent()
    {
        var childStart = new StartEvent("start");
        var book = AutoTask("book");
        var undo = new CompensationIntermediateThrowEvent("undo", null);
        var childEnd = new EndEvent("end");
        var child = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback-child",
            Activities =
            [
                childStart, book, undo, childEnd,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp")
            ],
            SequenceFlows = [new("f1", childStart, book), new("f2", book, undo), new("f3", undo, childEnd)]
        };
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>("failed-rollback-child")
            .DeployVersion(child, "<xml/>");

        var start = new StartEvent("start");
        var call = new CallActivity("call", "failed-rollback-child", [], []);
        var end = new EndEvent("end");
        var rollbackFailed = new BoundaryErrorEvent("rollbackFailed", "call", null);
        var escalate = AutoTask("escalate");
        var escalated = new EndEvent("escalated");
        var parent = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback-parent",
            Activities = [start, call, end, rollbackFailed, escalate, escalated],
            SequenceFlows =
            [
                new("p1", start, call), new("p2", call, end),
                new("p3", rollbackFailed, escalate), new("p4", escalate, escalated)
            ]
        };
        var parentDefinition = Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>("failed-rollback-parent");
        await parentDefinition.DeployVersion(parent, "<xml/>");

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(await parentDefinition.GetLatestDefinition());
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.AreEqual(1, snapshot.CompletedActivities.Count(a => a.ActivityId == "escalate"),
            "the parent is told once that the child failed, and its error boundary catches it");
        Assert.IsFalse(snapshot.CompletedActivities.Any(a => a.ActivityId == "end"),
            "the parent does not continue as if the child had completed");
    }

    [TestMethod]
    public async Task FailedActivity_InsideASubProcess_WithoutAnErrorBoundary_FailsTheInstance()
    {
        var subStart = new StartEvent("subStart");
        var work = new ScriptTask("work", "FAIL", "csharp");
        var subEnd = new EndEvent("subEnd");
        var sub = new SubProcess("sub")
        {
            Activities = [subStart, work, subEnd],
            SequenceFlows = [new("s1", subStart, work), new("s2", work, subEnd)]
        };
        var start = new StartEvent("start");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "unhandled-failure-in-sub-process",
            Activities = [start, sub, end],
            SequenceFlows = [new("f1", start, sub), new("f2", sub, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed, "nothing catches the failure, so the instance must end as failed");
    }

    private static (WorkflowDefinition Workflow, SubProcess Sub) AroundSubProcess(
        string workflowId, List<Activity> subActivities, List<SequenceFlow> subFlows)
    {
        var sub = new SubProcess("sub") { Activities = subActivities, SequenceFlows = subFlows };
        var start = new StartEvent("start");
        var after = AutoTask("after");
        var end = new EndEvent("end");
        return (new WorkflowDefinition
        {
            WorkflowId = workflowId,
            Activities = [start, sub, after, end],
            SequenceFlows = [new("f1", start, sub), new("f2", sub, after), new("f3", after, end)]
        }, sub);
    }

    [TestMethod]
    public async Task FailedActivity_CaughtByABoundaryInsideASubProcess_LetsTheSubProcessComplete()
    {
        var subStart = new StartEvent("subStart");
        var work = new ScriptTask("work", "FAIL", "csharp");
        var subEnd = new EndEvent("subEnd");
        var onError = new BoundaryErrorEvent("onError", "work", null);
        var fallback = AutoTask("fallback");
        var fallbackEnd = new EndEvent("fallbackEnd");
        var (workflow, _) = AroundSubProcess("caught-failure-in-sub-process",
            [subStart, work, subEnd, onError, fallback, fallbackEnd],
            [new("s1", subStart, work), new("s2", work, subEnd), new("s3", onError, fallback), new("s4", fallback, fallbackEnd)]);

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsFalse(snapshot.IsFailed, "the failure was caught inside the sub-process");
        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "after"),
            "the sub-process completes through the fallback path and the process goes on");
        Assert.IsNull(snapshot.CompletedActivities.Single(a => a.ActivityId == "sub").ErrorState,
            "the sub-process itself did not fail");
    }

    [TestMethod]
    public async Task FailedActivity_OnOneBranchOfASubProcess_LetsItCompleteThroughTheOtherBranch()
    {
        var subStart = new StartEvent("subStart");
        var fork = new ParallelGateway("fork", IsFork: true);
        var work = new ScriptTask("work", "FAIL", "csharp");
        var workEnd = new EndEvent("workEnd");
        var other = AutoTask("other");
        var otherEnd = new EndEvent("otherEnd");
        var (workflow, _) = AroundSubProcess("failed-branch-in-sub-process",
            [subStart, fork, work, workEnd, other, otherEnd],
            [
                new("s1", subStart, fork), new("s2", fork, work), new("s3", work, workEnd),
                new("s4", fork, other), new("s5", other, otherEnd)
            ]);

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsFalse(snapshot.IsFailed,
            "a branch that reached its end completes the sub-process, as it completes a process at the root");
        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "after"));
    }

    [TestMethod]
    public async Task FailedActivity_InsideNestedSubProcesses_FailsEachOfThem_AndTheInstance()
    {
        var innerStart = new StartEvent("innerStart");
        var work = new ScriptTask("work", "FAIL", "csharp");
        var innerEnd = new EndEvent("innerEnd");
        var inner = new SubProcess("inner")
        {
            Activities = [innerStart, work, innerEnd],
            SequenceFlows = [new("i1", innerStart, work), new("i2", work, innerEnd)]
        };
        var subStart = new StartEvent("subStart");
        var subEnd = new EndEvent("subEnd");
        var (workflow, _) = AroundSubProcess("unhandled-failure-in-nested-sub-process",
            [subStart, inner, subEnd],
            [new("s1", subStart, inner), new("s2", inner, subEnd)]);

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed);
        Assert.IsEmpty(snapshot.ActiveActivities);
        foreach (var id in new[] { "work", "inner", "sub" })
            Assert.IsNotNull(snapshot.CompletedActivities.Single(a => a.ActivityId == id).ErrorState,
                $"'{id}' carries the failure");
    }

    [TestMethod]
    public async Task FailedActivity_InsideASubProcess_IsStillCaughtByItsErrorBoundary()
    {
        var subStart = new StartEvent("subStart");
        var work = new ScriptTask("work", "FAIL", "csharp");
        var subEnd = new EndEvent("subEnd");
        var (workflow, _) = AroundSubProcess("boundary-on-sub-process",
            [subStart, work, subEnd], [new("s1", subStart, work), new("s2", work, subEnd)]);
        var onError = new BoundaryErrorEvent("onError", "sub", null);
        var fallback = AutoTask("fallback");
        var fallbackEnd = new EndEvent("fallbackEnd");
        workflow.Activities.AddRange([onError, fallback, fallbackEnd]);
        workflow.SequenceFlows.AddRange([new("f4", onError, fallback), new("f5", fallback, fallbackEnd)]);

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsFalse(snapshot.IsFailed);
        Assert.AreEqual(1, snapshot.CompletedActivities.Count(a => a.ActivityId == "fallback"),
            "the boundary fires once");
        Assert.IsFalse(snapshot.CompletedActivities.Any(a => a.ActivityId == "after"));
    }

    [TestMethod]
    public async Task FailedActivity_InsideACompensationHandlerSubProcess_FailsTheInstance()
    {
        var handlerStart = new StartEvent("handlerStart");
        var refund = new ScriptTask("refund", "FAIL", "csharp");
        var handlerEnd = new EndEvent("handlerEnd");
        var cancelBooking = new SubProcess("cancelBooking")
        {
            Activities = [handlerStart, refund, handlerEnd],
            SequenceFlows = [new("h1", handlerStart, refund), new("h2", refund, handlerEnd)]
        };
        var start = new StartEvent("start");
        var book = AutoTask("book");
        var undo = new CompensationIntermediateThrowEvent("undo", null);
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback-sub-process",
            Activities =
            [
                start, book, undo, end,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"), cancelBooking
            ],
            SequenceFlows = [new("f1", start, book), new("f2", book, undo), new("f3", undo, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed, "the handler sub-process failed, so the rollback and the instance fail");
        Assert.IsNotNull(snapshot.CompletedActivities.Single(a => a.ActivityId == "undo").ErrorState);
    }

    [TestMethod]
    public async Task FailedCompensationHandler_InsideASubProcess_WithoutAnErrorBoundary_FailsTheInstance()
    {
        var subStart = new StartEvent("subStart");
        var book = AutoTask("book");
        var undo = new CompensationIntermediateThrowEvent("undo", null);
        var subEnd = new EndEvent("subEnd");
        var order = new SubProcess("order")
        {
            Activities =
            [
                subStart, book, undo, subEnd,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp")
            ],
            SequenceFlows = [new("s1", subStart, book), new("s2", book, undo), new("s3", undo, subEnd)]
        };
        var start = new StartEvent("start");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback-in-sub-process-uncaught",
            Activities = [start, order, end],
            SequenceFlows = [new("f1", start, order), new("f2", order, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed, "nothing catches the failed rollback, so the instance must end as failed");
    }

    [TestMethod]
    public async Task FailedCompensationHandler_OfASagaRollback_FailsTheThrow_AndIsNotCaughtByItsOwnHandler()
    {
        var workflow = SagaWorkflow(new CompensationIntermediateThrowEvent("undo", null), rollbackFails: true);

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.AreEqual(1, snapshot.CompletedActivities.Count(a => a.ActivityId == "cancelBooking"),
            "the error handler that asked for the rollback does not catch its failure and start again");
        Assert.IsNotNull(snapshot.CompletedActivities.Single(a => a.ActivityId == "undo").ErrorState,
            "the compensation throw failed with its handler");
        Assert.IsFalse(snapshot.CompletedActivities.Any(a => a.ActivityId == "errEnd"),
            "the handler does not continue past the failed compensation");
        Assert.IsTrue(snapshot.IsFailed, "the failed rollback is caught by nothing, so the instance fails (#1142)");
    }

    [TestMethod]
    public async Task FailedActivity_InsideAnErrorEventSubProcess_FailsTheInstance()
    {
        var workflow = SagaWorkflow(new ScriptTask("notify", "FAIL", "csharp"));

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed,
            "the error handler itself failed and nothing caught it: the instance must end as failed");
    }

    [TestMethod]
    public async Task FailedActivity_InsideAnErrorEventSubProcess_OfASubProcess_FailsTheSubProcess()
    {
        var subStart = new StartEvent("subStart");
        var charge = new ScriptTask("charge", "FAIL", "csharp");
        var subEnd = new EndEvent("subEnd");
        var errStart = new ErrorStartEvent("errStart", null);
        var notify = new ScriptTask("notify", "FAIL", "csharp");
        var errEnd = new EndEvent("errEnd");
        var order = new SubProcess("order")
        {
            Activities =
            [
                subStart, charge, subEnd,
                new EventSubProcess("rollback")
                {
                    Activities = [errStart, notify, errEnd],
                    SequenceFlows = [new("e1", errStart, notify), new("e2", notify, errEnd)],
                    IsInterrupting = true
                }
            ],
            SequenceFlows = [new("s1", subStart, charge), new("s2", charge, subEnd)]
        };
        var start = new StartEvent("start");
        var after = AutoTask("after");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-handler-in-sub-process",
            Activities = [start, order, after, end],
            SequenceFlows = [new("f1", start, order), new("f2", order, after), new("f3", after, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed, "the failed handler fails the sub-process, and nothing catches that");
        Assert.IsFalse(snapshot.CompletedActivities.Any(a => a.ActivityId == "after"),
            "the process does not continue past the sub-process as if the handler had succeeded");
        Assert.IsNotNull(snapshot.CompletedActivities.Single(a => a.ActivityId == "order").ErrorState,
            "the sub-process itself failed");
    }

    [TestMethod]
    public async Task FailedActivity_InsideAnErrorEventSubProcess_OfATransaction_FailsTheInstance()
    {
        var txStart = new StartEvent("txStart");
        var charge = new ScriptTask("charge", "FAIL", "csharp");
        var txEnd = new EndEvent("txEnd");
        var errStart = new ErrorStartEvent("errStart", null);
        var notify = new ScriptTask("notify", "FAIL", "csharp");
        var errEnd = new EndEvent("errEnd");
        var tx = new Transaction("tx")
        {
            Activities =
            [
                txStart, charge, txEnd,
                new EventSubProcess("rollback")
                {
                    Activities = [errStart, notify, errEnd],
                    SequenceFlows = [new("e1", errStart, notify), new("e2", notify, errEnd)],
                    IsInterrupting = true
                }
            ],
            SequenceFlows = [new("t1", txStart, charge), new("t2", charge, txEnd)]
        };
        var start = new StartEvent("start");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-handler-in-transaction",
            Activities = [start, tx, end],
            SequenceFlows = [new("f1", start, tx), new("f2", tx, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed, "the transaction ends in Hazard and nothing catches its failure");
        Assert.IsFalse(snapshot.CompletedActivities.Any(a => a.ActivityId == "end"),
            "the process does not continue past the transaction");
    }

    [TestMethod]
    public async Task FailedActivity_InsideAnErrorEventSubProcess_CaughtByItsOwnBoundary_CompletesTheInstance()
    {
        var start = new StartEvent("start");
        var charge = new ScriptTask("charge", "FAIL", "csharp");
        var end = new EndEvent("end");
        var errStart = new ErrorStartEvent("errStart", null);
        var notify = new ScriptTask("notify", "FAIL", "csharp");
        var errEnd = new EndEvent("errEnd");
        var notifyFailed = new BoundaryErrorEvent("notifyFailed", "notify", null);
        var fallbackEnd = new EndEvent("fallbackEnd");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-handler-caught-inside",
            Activities =
            [
                start, charge, end,
                new EventSubProcess("rollback")
                {
                    Activities = [errStart, notify, errEnd, notifyFailed, fallbackEnd],
                    SequenceFlows =
                    [
                        new("e1", errStart, notify), new("e2", notify, errEnd),
                        new("e3", notifyFailed, fallbackEnd)
                    ],
                    IsInterrupting = true
                }
            ],
            SequenceFlows = [new("f1", start, charge), new("f2", charge, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsFalse(snapshot.IsFailed, "the boundary inside the handler caught its failure");
        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "fallbackEnd"),
            "the boundary path reaches the handler's end");
    }

    [TestMethod]
    public async Task FailedCompensationHandler_InsideASubProcess_IsCaughtByItsErrorBoundary()
    {
        var subStart = new StartEvent("subStart");
        var book = AutoTask("book");
        var undo = new CompensationIntermediateThrowEvent("undo", null);
        var subEnd = new EndEvent("subEnd");
        var order = new SubProcess("order")
        {
            Activities =
            [
                subStart, book, undo, subEnd,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp")
            ],
            SequenceFlows = [new("s1", subStart, book), new("s2", book, undo), new("s3", undo, subEnd)]
        };
        var start = new StartEvent("start");
        var end = new EndEvent("end");
        var rollbackFailed = new BoundaryErrorEvent("rollbackFailed", "order", null);
        var escalate = AutoTask("escalate");
        var escalated = new EndEvent("escalated");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback-caught",
            Activities = [start, order, end, rollbackFailed, escalate, escalated],
            SequenceFlows =
            [
                new("f1", start, order), new("f2", order, end),
                new("f3", rollbackFailed, escalate), new("f4", escalate, escalated)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsFalse(snapshot.IsFailed, "the error boundary caught the failed rollback");
        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "escalate"),
            "the boundary path runs");
        Assert.IsFalse(snapshot.CompletedActivities.Any(a => a.ActivityId == "subEnd"),
            "the sub-process does not continue past the failed compensation");
    }

    [TestMethod]
    public async Task FailedCompensationHandler_OfACancelledTransaction_TakesTheErrorBoundary_NotTheCancelBoundary()
    {
        var txStart = new StartEvent("txStart");
        var book = AutoTask("book");
        var cancelEnd = new CancelEndEvent("cancelEnd");
        var tx = new Transaction("tx")
        {
            Activities =
            [
                txStart, book, cancelEnd,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp")
            ],
            SequenceFlows = [new("t1", txStart, book), new("t2", book, cancelEnd)]
        };
        var start = new StartEvent("start");
        var end = new EndEvent("end");
        var onCancel = new CancelBoundaryEvent("onCancel", "tx");
        var cancelled = AutoTask("cancelled");
        var cancelledEnd = new EndEvent("cancelledEnd");
        var onError = new BoundaryErrorEvent("onError", "tx", null);
        var escalate = AutoTask("escalate");
        var escalated = new EndEvent("escalated");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback-in-transaction",
            Activities = [start, tx, end, onCancel, cancelled, cancelledEnd, onError, escalate, escalated],
            SequenceFlows =
            [
                new("f1", start, tx), new("f2", tx, end),
                new("f3", onCancel, cancelled), new("f4", cancelled, cancelledEnd),
                new("f5", onError, escalate), new("f6", escalate, escalated)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "escalate"),
            "a cancellation that could not be rolled back leaves through the error boundary");
        Assert.IsFalse(snapshot.CompletedActivities.Any(a => a.ActivityId == "cancelled"),
            "the transaction was not cleanly cancelled");
    }

    [TestMethod]
    public async Task FailedCompensationHandler_OfAThrowInsideATransaction_TakesTheErrorBoundary()
    {
        var txStart = new StartEvent("txStart");
        var book = AutoTask("book");
        var undo = new CompensationIntermediateThrowEvent("undo", null);
        var txEnd = new EndEvent("txEnd");
        var tx = new Transaction("tx")
        {
            Activities =
            [
                txStart, book, undo, txEnd,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp")
            ],
            SequenceFlows = [new("t1", txStart, book), new("t2", book, undo), new("t3", undo, txEnd)]
        };
        var start = new StartEvent("start");
        var end = new EndEvent("end");
        var onError = new BoundaryErrorEvent("onError", "tx", null);
        var escalate = AutoTask("escalate");
        var escalated = new EndEvent("escalated");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback-thrown-in-transaction",
            Activities = [start, tx, end, onError, escalate, escalated],
            SequenceFlows =
            [
                new("f1", start, tx), new("f2", tx, end),
                new("f3", onError, escalate), new("f4", escalate, escalated)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsFalse(snapshot.IsFailed, "the error boundary of the transaction caught the failed rollback");
        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "escalate"),
            "the boundary path runs");
        Assert.IsFalse(snapshot.CompletedActivities.Any(a => a.ActivityId == "txEnd"),
            "the transaction does not continue past the failed compensation");
    }

    [TestMethod]
    public async Task FailedCompensationHandler_OfACancelledTransaction_WithoutAnErrorBoundary_FailsTheInstance()
    {
        var txStart = new StartEvent("txStart");
        var book = AutoTask("book");
        var cancelEnd = new CancelEndEvent("cancelEnd");
        var tx = new Transaction("tx")
        {
            Activities =
            [
                txStart, book, cancelEnd,
                new CompensationBoundaryEvent("cbBook", "book", "cancelBooking"),
                new ScriptTask("cancelBooking", "FAIL", "csharp")
            ],
            SequenceFlows = [new("t1", txStart, book), new("t2", book, cancelEnd)]
        };
        var start = new StartEvent("start");
        var end = new EndEvent("end");
        var onCancel = new CancelBoundaryEvent("onCancel", "tx");
        var cancelled = AutoTask("cancelled");
        var cancelledEnd = new EndEvent("cancelledEnd");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "failed-rollback-in-transaction-uncaught",
            Activities = [start, tx, end, onCancel, cancelled, cancelledEnd],
            SequenceFlows =
            [
                new("f1", start, tx), new("f2", tx, end),
                new("f3", onCancel, cancelled), new("f4", cancelled, cancelledEnd)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var snapshot = await WaitForCondition(grain.GetPrimaryKey(), s => s.IsCompleted);

        Assert.IsTrue(snapshot.IsFailed, "nothing catches the failed rollback, so the instance fails");
        Assert.IsFalse(snapshot.CompletedActivities.Any(a => a.ActivityId == "cancelled"),
            "the transaction was not cleanly cancelled");
    }

    // ---------- Repeating timer on a non-interrupting event sub-process ----------

    [TestMethod]
    public async Task NonInterruptingTimerEventSubProcess_WithABoundedCycle_StopsAfterItsRepetitions()
    {
        var start = new StartEvent("start");
        var task = new TaskActivity("task");
        var end = new EndEvent("end");
        var remindStart = new TimerStartEvent("remindStart", new TimerDefinition(TimerType.Cycle, "R2/PT1H"));
        var remind = AutoTask("remind");
        var remindEnd = new EndEvent("remindEnd");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "bounded-reminder-esp",
            Activities =
            [
                start, task, end,
                new EventSubProcess("reminder")
                {
                    Activities = [remindStart, remind, remindEnd],
                    SequenceFlows = [new("r1", remindStart, remind), new("r2", remind, remindEnd)],
                    IsInterrupting = false
                }
            ],
            SequenceFlows = [new("f1", start, task), new("f2", task, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var instanceId = grain.GetPrimaryKey();

        // HandleTimerFired returns the due time of the next repetition, or null when there is none.
        var afterFirst = await grain.HandleTimerFired("remindStart", instanceId);
        var afterSecond = await grain.HandleTimerFired("remindStart", instanceId);

        Assert.IsNotNull(afterFirst, "R2: one repetition is left after the first fire");
        Assert.IsNull(afterSecond, "R2: the second fire is the last one, nothing may be re-armed");
    }

    // ---------- At-least-once timer tick ----------

    [TestMethod]
    public async Task RedeliveredTimerTick_FiresANonInterruptingBoundaryTimerOnce()
    {
        var start = new StartEvent("start");
        var task = new TaskActivity("task");
        var end = new EndEvent("end");
        var escalate = new TaskActivity("escalate");
        var escalateEnd = new EndEvent("escalateEnd");
        var sla = new BoundaryTimerEvent("sla", "task", new TimerDefinition(TimerType.Duration, "PT1H"), IsInterrupting: false);
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "redelivered-tick",
            Activities =
            [
                start, task, end, escalate, escalateEnd, sla
            ],
            SequenceFlows =
            [
                new("f1", start, task), new("f2", task, end),
                new("f3", sla, escalate),
                new("f4", escalate, escalateEnd)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var instanceId = grain.GetPrimaryKey();
        var host = (await QueryService.GetStateSnapshot(instanceId))!.ActiveActivities.Single(a => a.ActivityId == "task");

        // The callback grain delivers the tick again when the first call's reply is lost or its
        // reminder could not be removed; a one-shot (duration) timer is still due once.
        var dueAt = DateTimeOffset.UtcNow;
        await grain.HandleTimerFired("sla", host.ActivityInstanceId, dueAt);
        var second = await grain.HandleTimerFired("sla", host.ActivityInstanceId, dueAt);

        var snapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.AreEqual(1, snapshot!.ActiveActivities.Count(a => a.ActivityId == "escalate"),
            "one timer, one escalation");
        Assert.IsNull(second, "a one-shot timer re-arms nothing");
        Assert.IsTrue(snapshot.ActiveActivities.Any(a => a.ActivityId == "task"), "the host keeps running");
    }

    [TestMethod]
    public async Task RedeliveredTimerTick_OfACycleRepetition_ReArmsWithoutFiringAgain()
    {
        var start = new StartEvent("start");
        var task = new TaskActivity("task");
        var end = new EndEvent("end");
        var remind = new TaskActivity("remind");
        var remindEnd = new EndEvent("remindEnd");
        var reminder = new BoundaryTimerEvent("reminder", "task", new TimerDefinition(TimerType.Cycle, "R3/PT1H"), IsInterrupting: false);
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "redelivered-cycle-tick",
            Activities = [start, task, end, remind, remindEnd, reminder],
            SequenceFlows =
            [
                new("f1", start, task), new("f2", task, end),
                new("f3", reminder, remind), new("f4", remind, remindEnd)
            ]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var instanceId = grain.GetPrimaryKey();
        var host = (await QueryService.GetStateSnapshot(instanceId))!.ActiveActivities.Single(a => a.ActivityId == "task");
        var firstDue = DateTimeOffset.UtcNow;

        // The first repetition fires; its reply is lost, so the retry delivers the same tick again.
        var afterFirst = await grain.HandleTimerFired("reminder", host.ActivityInstanceId, firstDue);
        var afterRetry = await grain.HandleTimerFired("reminder", host.ActivityInstanceId, firstDue);
        var afterRetrySnapshot = await QueryService.GetStateSnapshot(instanceId);

        // The re-armed second repetition falls due later and fires.
        var afterSecond = await grain.HandleTimerFired("reminder", host.ActivityInstanceId, firstDue.AddHours(1));
        var afterSecondSnapshot = await QueryService.GetStateSnapshot(instanceId);

        Assert.AreEqual(TimeSpan.FromHours(1), afterFirst, "R3: two repetitions are left after the first");
        Assert.AreEqual(TimeSpan.FromHours(1), afterRetry,
            "the redelivered tick re-arms the next repetition the lost reply would have re-armed");
        Assert.AreEqual(1, afterRetrySnapshot!.ActiveActivities.Count(a => a.ActivityId == "remind"),
            "the redelivered tick does not fire the repetition again");
        Assert.AreEqual(TimeSpan.FromHours(1), afterSecond, "R3: one repetition is left after the second");
        Assert.AreEqual(2, afterSecondSnapshot!.ActiveActivities.Count(a => a.ActivityId == "remind"),
            "the next repetition still fires");
    }

    [TestMethod]
    public async Task RedeliveredTimerTick_FiresANonInterruptingTimerEventSubProcessOnce()
    {
        var start = new StartEvent("start");
        var task = new TaskActivity("task");
        var end = new EndEvent("end");
        var remindStart = new TimerStartEvent("remindStart", new TimerDefinition(TimerType.Duration, "PT1H"));
        var remind = new TaskActivity("remind");
        var remindEnd = new EndEvent("remindEnd");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "redelivered-tick-esp",
            Activities =
            [
                start, task, end,
                new EventSubProcess("reminder")
                {
                    Activities = [remindStart, remind, remindEnd],
                    SequenceFlows = [new("r1", remindStart, remind), new("r2", remind, remindEnd)],
                    IsInterrupting = false
                }
            ],
            SequenceFlows = [new("f1", start, task), new("f2", task, end)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var instanceId = grain.GetPrimaryKey();

        var dueAt = DateTimeOffset.UtcNow;
        await grain.HandleTimerFired("remindStart", instanceId, dueAt);
        await grain.HandleTimerFired("remindStart", instanceId, dueAt);

        var snapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.AreEqual(1, snapshot!.ActiveActivities.Count(a => a.ActivityId == "remind"),
            "one timer, one handler");
    }

    // ---------- Non-interrupting boundary that fires more than once ----------

    [TestMethod]
    public async Task NonInterruptingMessageBoundary_ReceivesEveryMessage_WhileItsHostIsActive()
    {
        var start = new StartEvent("start");
        var task = new TaskActivity("task");
        var end = new EndEvent("end");
        var boundary = new MessageBoundaryEvent("statusUpdate", "task", "msg", IsInterrupting: false);
        var record = new TaskActivity("record");
        var recordEnd = new EndEvent("recordEnd");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "repeated-message-boundary",
            Activities = [start, task, end, boundary, record, recordEnd],
            SequenceFlows =
            [
                new("f1", start, task), new("f2", task, end),
                new("f3", boundary, record), new("f4", record, recordEnd)
            ],
            Messages = [new MessageDefinition("msg", "orderStatus", "orderId")]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        dynamic variables = new ExpandoObject();
        variables.orderId = "order-42";
        await grain.StartWorkflow(workflow, variables: (ExpandoObject)variables);
        var correlation = Cluster.GrainFactory.GetGrain<IMessageCorrelationGrain>(
            MessageCorrelationKey.Build("orderStatus", "order-42"));

        var first = await correlation.DeliverMessage(new ExpandoObject()) is not null;
        var second = await correlation.DeliverMessage(new ExpandoObject()) is not null;

        Assert.IsTrue(first, "the first status update is delivered");
        Assert.IsTrue(second, "the host is still active, so the second status update is delivered too");
        var snapshot = await QueryService.GetStateSnapshot(grain.GetPrimaryKey());
        Assert.AreEqual(2, snapshot!.ActiveActivities.Count(a => a.ActivityId == "record"),
            "each status update starts the boundary path");
    }

    [TestMethod]
    public async Task NonInterruptingSignalBoundary_ReceivesEveryBroadcast_WhileItsHostIsActive()
    {
        var start = new StartEvent("start");
        var task = new TaskActivity("task");
        var end = new EndEvent("end");
        var boundary = new SignalBoundaryEvent("priceChanged", "task", "sig", IsInterrupting: false);
        var record = new TaskActivity("record");
        var recordEnd = new EndEvent("recordEnd");
        var signalName = $"price-{Guid.NewGuid():N}";
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "repeated-signal-boundary",
            Activities = [start, task, end, boundary, record, recordEnd],
            SequenceFlows =
            [
                new("f1", start, task), new("f2", task, end),
                new("f3", boundary, record), new("f4", record, recordEnd)
            ],
            Signals = [new SignalDefinition("sig", signalName)]
        };

        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(workflow);
        var instanceId = grain.GetPrimaryKey();

        Assert.AreEqual(1, await BroadcastSignalWhenSubscribed(signalName), "first broadcast");
        await WaitForCondition(instanceId, s => s.ActiveActivities.Any(a => a.ActivityId == "record"));
        // Gives a re-subscription, if the engine makes one, the same time the first subscription had.
        var second = await BroadcastSignalWhenSubscribed(signalName, timeoutMs: 5000);

        Assert.AreEqual(1, second, "the host is still active, so the second broadcast reaches it too");
        var snapshot = await WaitForCondition(instanceId,
            s => s.ActiveActivities.Count(a => a.ActivityId == "record") == 2, timeoutMs: 5000);
        Assert.AreEqual(2, snapshot.ActiveActivities.Count(a => a.ActivityId == "record"),
            "each broadcast starts the boundary path");
    }
}
