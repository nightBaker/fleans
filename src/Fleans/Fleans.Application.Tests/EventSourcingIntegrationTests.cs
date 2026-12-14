using Fleans.Application.Abstractions.Events;
using Fleans.Application.Grains;
using Fleans.Application.Projections;
using Fleans.Application.QueryModels;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Events;
using Fleans.Domain.Sequences;
using Fleans.Domain.States;
using Fleans.Persistence;
using Fleans.Persistence.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Orleans.Runtime;
using Orleans.Streams;
using System.Dynamic;

namespace Fleans.Application.Tests;

[TestClass]
public class EventSourcingIntegrationTests : WorkflowTestBase
{
    [TestMethod]
    public async Task WorkflowStarted_StoresGrainKeyAsInstanceId()
    {
        // Arrange — replay rebuilds State.Id from WorkflowStarted.InstanceId, and effects
        // (message/signal/timer registrations) address the instance by State.Id. A fresh Guid here
        // was masked at runtime only because the first state projection overwrote State.Id.
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);

        // Act
        await grain.StartWorkflow(CreateSimpleWorkflow("es-started-instance-id"));

        // Assert
        var events = await GetSiloService<IEventStore>().ReadEventsAsync(instanceId, afterVersion: 0);
        var started = events.OfType<WorkflowStarted>().Single();
        Assert.AreEqual(instanceId, started.InstanceId);
    }

    [TestMethod]
    public async Task StateRecovery_WithoutSnapshotOrReadModel_ReplaysAllEventsIncludingWorkflowStarted()
    {
        // Arrange — an instance waiting on task2, then its snapshot and read-model row removed:
        // the journal alone must be enough (#833). Deployed, so the reactivated grain can load
        // its definition by ProcessDefinitionId.
        var workflow = (WorkflowDefinition)CreateSequentialWorkflow();
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId)
            .DeployVersion(workflow, "<placeholder/>");
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = grain.GetPrimaryKey();
        await grain.StartWorkflow(await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId).GetLatestDefinition());
        await grain.CompleteActivity("task1", new ExpandoObject());
        await WaitForProjection(instanceId);
        await ForceAllGrainDeactivation(instanceId);

        var dbFactory = GetSiloService<IDbContextFactory<FleanCommandDbContext>>();
        await using (var journal = await JournalDb())
            await journal.WorkflowSnapshots.Where(s => s.InstanceId == instanceId).ExecuteDeleteAsync();
        await using (var db = await dbFactory.CreateDbContextAsync())
            await db.WorkflowInstances.Where(s => s.Id == instanceId).ExecuteDeleteAsync();

        // Act — the grain is inactive and has no snapshot, so this activation replays every event
        await grain.CompleteActivity("task2", new ExpandoObject());

        // Assert
        var snapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsNotNull(snapshot);
        Assert.IsTrue(snapshot.IsCompleted);
        Assert.IsFalse(snapshot.IsFailed);

        await WaitForProjection(instanceId);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var versions = await JournalVersions(instanceId);
            CollectionAssert.AreEqual(Enumerable.Range(1, versions.Count).ToList(), versions,
                "the replayed grain must continue at the right version — no skipped or duplicated events");
            var row = await db.WorkflowInstances.SingleAsync(s => s.Id == instanceId);
            Assert.IsTrue(row.IsCompleted, "the replayed grain must have had the read-model row rewritten");
        }
    }

    [TestMethod]
    public async Task StateRecovery_RestoresStateTheReadModelDoesNotStore()
    {
        // Arrange — TransactionOutcomes lives only in the grain state (the WorkflowInstances read
        // model ignores it), so it survives reactivation only if the snapshot holds the full state
        // or replay starts from the first event.
        var start = new StartEvent("start");
        var txStart = new StartEvent("tx_start");
        var txTask = new TaskActivity("tx_task");
        var txEnd = new EndEvent("tx_end");
        var tx = new Transaction("tx")
        {
            Activities = [txStart, txTask, txEnd],
            SequenceFlows =
            [
                new SequenceFlow("tx_sf1", txStart, txTask),
                new SequenceFlow("tx_sf2", txTask, txEnd)
            ]
        };
        var waitAfter = new TaskActivity("after");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "es-full-state-recovery",
            Activities = [start, tx, waitAfter, end],
            SequenceFlows =
            [
                new SequenceFlow("f1", start, tx),
                new SequenceFlow("f2", tx, waitAfter),
                new SequenceFlow("f3", waitAfter, end)
            ]
        };
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId)
            .DeployVersion(workflow, "<placeholder/>");
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = grain.GetPrimaryKey();
        await grain.StartWorkflow(await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId).GetLatestDefinition());
        await grain.CompleteActivity("tx_task", new ExpandoObject());
        Assert.AreEqual(1, (await grain.GetTransactionOutcomes()).Count);

        // Act
        await ForceAllGrainDeactivation(instanceId);
        var outcomes = await grain.GetTransactionOutcomes();

        // Assert
        Assert.AreEqual(1, outcomes.Count, "the transaction outcome must survive reactivation");
        Assert.AreEqual(TransactionOutcome.Completed, outcomes.Values.Single().Outcome);
    }

    [TestMethod]
    [DoNotParallelize] // listens to the process-wide Fleans meter
    public async Task ActivityDuration_SpanningReactivation_IsMeasuredFromTheJournal()
    {
        // Arrange — task1 spawns, the grain deactivates, task1 completes in a new activation
        var measurements = new System.Collections.Concurrent.ConcurrentBag<double>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "Fleans" && instrument.Name == "fleans.activity.duration")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => measurements.Add(value));
        listener.Start();

        var workflow = (WorkflowDefinition)CreateSequentialWorkflow();
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId)
            .DeployVersion(workflow, "<placeholder/>");
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        await grain.StartWorkflow(await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId).GetLatestDefinition());
        await ForceAllGrainDeactivation(grain.GetPrimaryKey());
        await Task.Delay(TimeSpan.FromMilliseconds(400));
        measurements.Clear();

        // Act
        await grain.CompleteActivity("task1", new ExpandoObject());

        // Assert
        Assert.IsTrue(measurements.Any(ms => ms >= 400),
            "task1's duration must include the time before the reactivation");
    }

    [TestMethod]
    [DoNotParallelize] // listens to the process-wide Fleans meter
    public async Task ScaleMetrics_ProcessDurationSpansReactivation_AndIsNotReEmittedOnReplay()
    {
        // Arrange — start, deactivate, wait, then finish in a new activation
        using var metrics = new FleansDiagnosticsTests.MetricsCapture();
        var workflow = (WorkflowDefinition)CreateSequentialWorkflow();
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId)
            .DeployVersion(workflow, "<placeholder/>");
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = grain.GetPrimaryKey();
        await grain.StartWorkflow(await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId).GetLatestDefinition());
        await ForceAllGrainDeactivation(instanceId);
        await Task.Delay(TimeSpan.FromMilliseconds(400));

        // Act
        await grain.CompleteActivity("task1", new ExpandoObject());
        await grain.CompleteActivity("task2", new ExpandoObject());
        await WaitForProjection(instanceId);

        // Assert — one completed-duration sample, measured from the journaled start
        List<FleansDiagnosticsTests.Measurement> Durations() => metrics.Of("fleans.workflow.duration")
            .Where(m => Equals(m.Tag("process.definition.key"), workflow.WorkflowId)).ToList();
        var duration = Durations().Single();
        Assert.AreEqual("completed", duration.Tag("result"));
        Assert.IsTrue(duration.Value >= 0.4, $"the duration ({duration.Value}s) must include the time before the reactivation");
        Assert.IsTrue(metrics.Of("fleans.journal.append.duration").Any(m => Equals(m.Tag("result"), "appended")));
        Assert.IsTrue(metrics.Of("fleans.projection.lag").Any(), "the projector records its lag on each write");

        // Act — a new activation replays the journal, WorkflowCompleted included
        await ForceAllGrainDeactivation(instanceId);
        Assert.IsTrue(await grain.AsReference<IWorkflowInstanceInspector>().IsProjectionCaughtUp());

        // Assert — replay records nothing
        Assert.AreEqual(1, Durations().Count, "replay must not record the duration again");
    }

    [TestMethod]
    public async Task StateRecovery_AfterDeactivation_ShouldMatchPreDeactivationState()
    {
        // Arrange — run a simple workflow to completion
        var workflow = CreateSequentialWorkflow();
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        await grain.StartWorkflow(workflow);

        dynamic vars = new ExpandoObject();
        vars.result = "done";
        await grain.CompleteActivity("task1", (ExpandoObject)vars);
        await grain.CompleteActivity("task2", new ExpandoObject());

        // Record pre-deactivation state
        var preSnapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsNotNull(preSnapshot);
        Assert.IsTrue(preSnapshot.IsCompleted);

        // Act — deactivate and reactivate
        await ForceAllGrainDeactivation();

        // Trigger reactivation by calling a method
        var postGrain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        var postId = await postGrain.GetWorkflowInstanceId();

        // Assert — state should match after reactivation
        // Query via the projected query store (written during ApplyUpdatesToStorage)
        var postSnapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsNotNull(postSnapshot);
        Assert.AreEqual(preSnapshot.IsStarted, postSnapshot.IsStarted);
        Assert.AreEqual(preSnapshot.IsCompleted, postSnapshot.IsCompleted);
        Assert.AreEqual(preSnapshot.CompletedActivities.Count, postSnapshot.CompletedActivities.Count);
        Assert.AreEqual(preSnapshot.ActiveActivities.Count, postSnapshot.ActiveActivities.Count);

        // Verify completed activity IDs match
        var preCompletedIds = preSnapshot.CompletedActivities.Select(a => a.ActivityId).OrderBy(x => x).ToList();
        var postCompletedIds = postSnapshot.CompletedActivities.Select(a => a.ActivityId).OrderBy(x => x).ToList();
        CollectionAssert.AreEqual(preCompletedIds, postCompletedIds);

        // Verify grain still reports correct instance ID
        Assert.AreEqual(instanceId, postId);
    }

    [TestMethod]
    public async Task StateRecovery_ParallelWorkflow_ShouldPreserveAllBranches()
    {
        // Arrange — run a fork-join workflow to completion
        var workflow = CreateForkJoinWorkflow();
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        await grain.StartWorkflow(workflow);

        dynamic vars1 = new ExpandoObject();
        vars1.fromBranch1 = "value1";
        await grain.CompleteActivity("task1", (ExpandoObject)vars1);

        dynamic vars2 = new ExpandoObject();
        vars2.fromBranch2 = "value2";
        await grain.CompleteActivity("task2", (ExpandoObject)vars2);

        var preSnapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsNotNull(preSnapshot);
        Assert.IsTrue(preSnapshot.IsCompleted);

        // Act — deactivate and reactivate
        await ForceAllGrainDeactivation();
        var postGrain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        await postGrain.GetWorkflowInstanceId();

        // Assert
        var postSnapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsNotNull(postSnapshot);
        Assert.IsTrue(postSnapshot.IsCompleted);
        Assert.AreEqual(preSnapshot.CompletedActivities.Count, postSnapshot.CompletedActivities.Count);

        // Verify merged variables survived
        var mergedScope = postSnapshot.VariableStates.Single();
        Assert.IsTrue(mergedScope.Variables.ContainsKey("fromBranch1"));
        Assert.IsTrue(mergedScope.Variables.ContainsKey("fromBranch2"));
        Assert.AreEqual("value1", mergedScope.Variables["fromBranch1"]);
        Assert.AreEqual("value2", mergedScope.Variables["fromBranch2"]);
    }

    [TestMethod]
    public async Task MidExecutionRecovery_ShouldResumeAfterDeactivation()
    {
        // Arrange — workflow with message catch: start → task1 → messageCatch → task2 → end
        // Must deploy via factory so ProcessDefinitionId is set and grain can reload
        // the definition from ProcessDefinitionGrain on reactivation.
        var msgDef = new MessageDefinition("msg1", "paymentReceived", "orderId");
        var start = new StartEvent("start");
        var task1 = new TaskActivity("task1");
        var msgCatch = new MessageIntermediateCatchEvent("waitPayment", "msg1");
        var task2 = new TaskActivity("task2");
        var end = new EndEvent("end");

        var workflow = new WorkflowDefinition
        {
            WorkflowId = "mid-exec-recovery",
            Activities = [start, task1, msgCatch, task2, end],
            SequenceFlows =
            [
                new SequenceFlow("f1", start, task1),
                new SequenceFlow("f2", task1, msgCatch),
                new SequenceFlow("f3", msgCatch, task2),
                new SequenceFlow("f4", task2, end)
            ],
            Messages = [msgDef]
        };

        // Deploy via ProcessDefinitionGrain so ProcessDefinitionId is persisted
        var processGrain = Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>("mid-exec-recovery");
        await processGrain.DeployVersion(workflow, "<bpmn/>");
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);

        await grain.StartWorkflow(await processGrain.GetLatestDefinition());

        // Complete task1 with orderId for message correlation
        dynamic vars = new ExpandoObject();
        vars.orderId = "order-456";
        await grain.CompleteActivity("task1", (ExpandoObject)vars);

        // Verify workflow is waiting at message catch
        var midSnapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsFalse(midSnapshot!.IsCompleted);
        Assert.IsTrue(midSnapshot.ActiveActivities.Any(a => a.ActivityId == "waitPayment"));

        // Act — deactivate grain while waiting for message
        await ForceAllGrainDeactivation();

        // Send message via correlation grain (full correlation path per design review)
        var grainKey = MessageCorrelationKey.Build("paymentReceived", "order-456");
        var correlationGrain = Cluster.GrainFactory.GetGrain<IMessageCorrelationGrain>(grainKey);
        dynamic msgVars = new ExpandoObject();
        msgVars.paymentStatus = "confirmed";
        var delivered = await correlationGrain.DeliverMessage((ExpandoObject)msgVars) is not null;

        Assert.IsTrue(delivered, "Message should be delivered after grain reactivation");

        // Complete task2 to finish workflow
        var reactivatedGrain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        await reactivatedGrain.CompleteActivity("task2", new ExpandoObject());

        // Assert — workflow completed after mid-execution recovery
        var finalSnapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsTrue(finalSnapshot!.IsCompleted);
        Assert.IsTrue(finalSnapshot.CompletedActivities.Any(a => a.ActivityId == "waitPayment"));
        Assert.IsTrue(finalSnapshot.CompletedActivities.Any(a => a.ActivityId == "task2"));
    }

    [TestMethod]
    public async Task Projection_ReadModelCatchesUpAfterEachChange_WhileSnapshotsReadTheirOwnWrites()
    {
        // The projector writes the row asynchronously (#861); the state endpoint still sees each
        // step at once, because the grain answers until the row says completed.
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        var dbFactory = GetSiloService<IDbContextFactory<FleanCommandDbContext>>();

        async Task<WorkflowInstanceState> Row(string step)
        {
            await WaitForProjection(instanceId);
            await using var db = await dbFactory.CreateDbContextAsync();
            var row = await db.WorkflowInstances.SingleOrDefaultAsync(s => s.Id == instanceId);
            Assert.IsNotNull(row, $"read model missing after {step}");
            return row;
        }

        await grain.StartWorkflow(CreateSequentialWorkflow());
        Assert.IsTrue((await QueryService.GetStateSnapshot(instanceId))!.IsStarted, "read-your-writes after start");
        var started = await Row("StartWorkflow");
        Assert.IsNotNull(started.CreatedAt);
        Assert.IsTrue(started.IsStarted);
        await grain.CompleteActivity("task1", new ExpandoObject());
        Assert.IsFalse((await Row("task1")).IsCompleted);
        await grain.CompleteActivity("task2", new ExpandoObject());
        Assert.IsTrue((await QueryService.GetStateSnapshot(instanceId))!.IsCompleted, "read-your-writes after completion");
        Assert.IsTrue((await Row("task2")).IsCompleted);
        var snapshot = await QueryService.GetStateSnapshot(instanceId); // completed: served by the read model
        Assert.IsNotNull(snapshot);
        Assert.IsTrue(snapshot.CompletedActivities.Any(a => a.ActivityId == "task2"),
            "a completed instance's details are written with its row");
    }

    [TestMethod]
    public async Task Projection_StateOfAnUnknownInstance_IsNotFound()
    {
        // No row: the grain answers, and an id that was never started has nothing to show.
        Assert.IsNull(await QueryService.GetStateSnapshot(Guid.NewGuid()));
    }

    [TestMethod]
    public async Task Projection_RedeliveredNotification_IsSkipped()
    {
        // Arrange — a completed, projected instance
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        await grain.StartWorkflow(CreateSequentialWorkflow());
        await grain.CompleteActivity("task1", new ExpandoObject());
        await grain.CompleteActivity("task2", new ExpandoObject());
        await WaitForProjection(instanceId);
        var writesBefore = FaultInjectingWorkflowStateProjection.WritesOf(instanceId).Count;
        var skippedBefore = CapturedLogEvents.Count<WorkflowInstanceProjector>(ProjectorSkippedEventId);

        // Act — the stream delivers an old notification again (at-least-once)
        await GetSiloService<IClusterClient>().GetStreamProvider(WorkflowEventStreams.StreamProvider)
            .GetStream<InstanceAdvanced>(InstanceAdvancedStreamOf(instanceId))
            .OnNextAsync(new InstanceAdvanced(instanceId, 1, DateTimeOffset.UtcNow));

        // Assert — either skipped in memory (live projector) or a no-op write (reactivated one)
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (CapturedLogEvents.Count<WorkflowInstanceProjector>(ProjectorSkippedEventId) == skippedBefore
               && FaultInjectingWorkflowStateProjection.WritesOf(instanceId).Count == writesBefore
               && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.IsTrue(DateTime.UtcNow < deadline, "the notification was not handled");
        Assert.IsTrue(await grain.AsReference<IWorkflowInstanceInspector>().IsProjectionCaughtUp());
        var snapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsNotNull(snapshot);
        Assert.IsTrue(snapshot.IsCompleted, "a late notification never rolls the read model back");
    }

    [TestMethod]
    public async Task Projection_LateNotificationForAPurgedInstance_DoesNotResurrectItsRow()
    {
        // Arrange — a purge (#862) deleted the journal and the read model; a notification sent
        // before it is still on its way
        var instanceId = Guid.NewGuid();
        var skippedBefore = CapturedLogEvents.Count<WorkflowInstanceProjector>(ProjectorJournalGoneEventId);

        // Act
        await GetSiloService<IClusterClient>().GetStreamProvider(WorkflowEventStreams.StreamProvider)
            .GetStream<InstanceAdvanced>(InstanceAdvancedStreamOf(instanceId))
            .OnNextAsync(new InstanceAdvanced(instanceId, 3, DateTimeOffset.UtcNow));

        // Assert
        await CapturedLogEvents.WaitFor<WorkflowInstanceProjector>(ProjectorJournalGoneEventId, skippedBefore + 1);
        await using var db = await GetSiloService<IDbContextFactory<FleanCommandDbContext>>().CreateDbContextAsync();
        Assert.IsFalse(await db.WorkflowInstances.AnyAsync(s => s.Id == instanceId), "no row without a journal");
        Assert.IsEmpty(FaultInjectingWorkflowStateProjection.WritesOf(instanceId));
    }

    private StreamId InstanceAdvancedStreamOf(Guid instanceId) => StreamId.Create(
        WorkflowEventStreams.InstanceAdvancedStreamNamespace,
        WorkflowEventStreams.InstanceAdvancedStreamKey(GetSiloService<IOptions<ProjectorOptions>>().Value.BucketFor(instanceId)));

    private const int ProjectorJournalGoneEventId = 4074;
    private const int ProjectorSkippedEventId = 4071;
    private const int ProjectionBehindEventId = 1133;

    [TestMethod]
    public async Task Projection_RunningInstance_WritesItsRowOnlyWhenItChanges()
    {
        // Arrange — a sequential script loop: many appends, none of which touch the row (#878)
        const int iterations = 5;
        var start = new StartEvent("start");
        var loop = new MultiInstanceActivity(
            "loop",
            new ScriptTask("loop", "_context.result = \"done-\" + _context.loopCounter"),
            IsSequential: true,
            LoopCardinality: iterations);
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = "es-projection-write-on-change",
            Activities = [start, loop, end],
            SequenceFlows =
            [
                new SequenceFlow("s1", start, loop),
                new SequenceFlow("s2", loop, end)
            ]
        };
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);

        // Act
        await grain.StartWorkflow(workflow);
        InstanceStateSnapshot? snapshot = null;
        for (var i = 0; i < 100 && snapshot?.IsCompleted != true; i++) // scripts run on the executor grain
        {
            await Task.Delay(100);
            snapshot = await QueryService.GetStateSnapshot(instanceId);
        }

        // Assert
        Assert.IsNotNull(snapshot);
        Assert.IsTrue(snapshot.IsCompleted);
        Assert.AreEqual(iterations + 1, snapshot.CompletedActivities.Count(a => a.ActivityId == "loop"));
        await WaitForProjection(instanceId);
        var writes = FaultInjectingWorkflowStateProjection.WritesOf(instanceId);
        var whileRunning = writes.Count(w => !w.IsCompleted);
        Assert.IsLessThanOrEqualTo(3, whileRunning,
            $"a running instance is projected only when its row changes, not on each of its appends ({whileRunning} writes)");
        // Once, or twice when the instance completes before the projector reads its first
        // notification (scripts no longer wait for a stream poll): the projector then writes the
        // completed row, retires, and the completing append's own notification reactivates it for
        // a second write at the same version, which the row's ProjectedVersion guard makes a no-op.
        Assert.IsLessThanOrEqualTo(2, writes.Count(w => w.IsCompleted),
            "the completing append is projected, row and details, at most twice");
        Assert.IsGreaterThanOrEqualTo(1, writes.Count(w => w.IsCompleted), "the completing append is projected");
        Assert.IsGreaterThan(whileRunning + 1, (await JournalVersions(instanceId)).Count,
            "the loop must append more often than the row is written for this test to mean anything");
    }

    [TestMethod]
    public async Task StateRecovery_StaleReadModelRow_IsRepairedOnActivation()
    {
        // Arrange — the completing write lost (the silo stopped after the append): the stored row
        // still says running. Content, not a version, tells the next activation.
        var workflow = (WorkflowDefinition)CreateSequentialWorkflow();
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId)
            .DeployVersion(workflow, "<placeholder/>");
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = grain.GetPrimaryKey();
        await grain.StartWorkflow(await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId).GetLatestDefinition());
        await grain.CompleteActivity("task1", new ExpandoObject());
        await grain.CompleteActivity("task2", new ExpandoObject());
        await WaitForProjection(instanceId);
        await ForceAllGrainDeactivation(instanceId);

        // A lost write looks like this: the row holds an earlier version's content and version
        var dbFactory = GetSiloService<IDbContextFactory<FleanCommandDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            await db.WorkflowActivityInstanceEntries.Where(e => e.WorkflowInstanceId == instanceId).ExecuteDeleteAsync();
            await db.WorkflowInstances.Where(s => s.Id == instanceId)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.IsCompleted, false)
                    .SetProperty(s => s.CompletedAt, (DateTimeOffset?)null)
                    .SetProperty(s => EF.Property<int>(s, "ProjectedVersion"), 1));
        }

        // Act — any call activates the grain; nothing is appended
        await grain.GetWorkflowInstanceId();

        // Assert — the activation asked the projector to catch up
        await WaitForProjection(instanceId);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var row = await db.WorkflowInstances.Include(s => s.Entries).SingleAsync(s => s.Id == instanceId);
            Assert.IsTrue(row.IsCompleted, "activation must get a row that differs from the journal's state rewritten");
            Assert.IsNotNull(row.CompletedAt);
            Assert.IsTrue(row.Entries.Any(e => e.ActivityId == "task2"), "the completed instance's details are rewritten too");
        }
    }

    [TestMethod]
    public async Task StateRecovery_UpToDateReadModelRow_IsNotRewrittenOnActivation()
    {
        // Arrange
        var workflow = (WorkflowDefinition)CreateSequentialWorkflow();
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId)
            .DeployVersion(workflow, "<placeholder/>");
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = grain.GetPrimaryKey();
        await grain.StartWorkflow(await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId).GetLatestDefinition());
        await grain.CompleteActivity("task1", new ExpandoObject());
        await WaitForProjection(instanceId);
        await ForceAllGrainDeactivation(instanceId);
        var behindBefore = CapturedLogEvents.Count<WorkflowInstance>(ProjectionBehindEventId);

        // Act
        await grain.GetWorkflowInstanceId();

        // Assert — timestamps compare at stored (microsecond) precision, so the row read back equals
        // the replayed state's, and the activation does not ask the projector again (1133)
        Assert.AreEqual(behindBefore, CapturedLogEvents.Count<WorkflowInstance>(ProjectionBehindEventId));
        Assert.IsTrue(await grain.AsReference<IWorkflowInstanceInspector>().IsProjectionCaughtUp());
    }

    [TestMethod]
    public async Task Snapshot_IsWrittenEverySnapshotInterval()
    {
        // Arrange
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        var dbFactory = GetSiloService<IDbContextFactory<FleanJournalDbContext>>();

        // Act
        await grain.StartWorkflow(CreateSequentialWorkflow());
        await grain.CompleteActivity("task1", new ExpandoObject());
        await grain.CompleteActivity("task2", new ExpandoObject());

        // Assert — a snapshot exists, covers a stored version, and lags by less than one interval
        await using var db = await dbFactory.CreateDbContextAsync();
        var eventCount = (await JournalVersions(instanceId)).Count;
        Assert.IsGreaterThanOrEqualTo(TestSnapshotInterval, eventCount, "the workflow must cross one interval");
        var snapshot = await db.WorkflowSnapshots.AsNoTracking().SingleAsync(s => s.InstanceId == instanceId);
        Assert.IsLessThanOrEqualTo(eventCount, snapshot.Version);
        Assert.IsLessThan(TestSnapshotInterval, eventCount - snapshot.Version);
    }

    [TestMethod]
    public async Task Snapshot_FailedWrite_IsRetriedWithoutAnotherAppend()
    {
        // Arrange — every snapshot write fails while the workflow runs to completion, so the
        // instance ends with no snapshot and no further append to write one (#861)
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        var dbFactory = GetSiloService<IDbContextFactory<FleanJournalDbContext>>();
        FaultInjectingEventStore.FailSnapshotWrites(instanceId);
        await grain.StartWorkflow(CreateSequentialWorkflow());
        await grain.CompleteActivity("task1", new ExpandoObject());
        await grain.CompleteActivity("task2", new ExpandoObject());
        var eventCount = (await JournalVersions(instanceId)).Count;
        Assert.IsGreaterThanOrEqualTo(TestSnapshotInterval, eventCount, "the workflow must cross one interval");

        // Act — the store recovers; nothing calls the grain again
        FaultInjectingEventStore.FailSnapshotWrites(instanceId, fail: false);

        // Assert — the grain's retry writes the snapshot at the journal's version
        WorkflowSnapshotEntity? snapshot = null;
        // Polls until found; the long deadline only covers a slow run whose first retries (2 s
        // doubling) all fell before the store recovered.
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (snapshot is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);
            await using var db = await dbFactory.CreateDbContextAsync();
            snapshot = await db.WorkflowSnapshots.AsNoTracking().SingleOrDefaultAsync(s => s.InstanceId == instanceId);
        }
        Assert.IsNotNull(snapshot, "the failed snapshot write must be retried");
        Assert.AreEqual(eventCount, snapshot.Version);
    }

    [TestMethod]
    public async Task Snapshot_FailedInAnEarlierActivation_IsWrittenOnActivation()
    {
        // Arrange — the snapshot writes fail and the activation ends before any retry succeeds
        // (a silo restart, or retries that gave up): nothing else would write one (#861)
        var workflow = (WorkflowDefinition)CreateSequentialWorkflow();
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId)
            .DeployVersion(workflow, "<placeholder/>");
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = grain.GetPrimaryKey();
        FaultInjectingEventStore.FailSnapshotWrites(instanceId);
        await grain.StartWorkflow(await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId).GetLatestDefinition());
        await grain.CompleteActivity("task1", new ExpandoObject());
        await grain.CompleteActivity("task2", new ExpandoObject());
        var eventCount = (await JournalVersions(instanceId)).Count;
        Assert.IsGreaterThanOrEqualTo(TestSnapshotInterval, eventCount, "the workflow must cross one interval");
        await ForceAllGrainDeactivation(instanceId);
        FaultInjectingEventStore.FailSnapshotWrites(instanceId, fail: false);

        // Act
        await grain.GetWorkflowInstanceId();

        // Assert — the activation wrote the snapshot before serving the call
        await using var db = await GetSiloService<IDbContextFactory<FleanJournalDbContext>>().CreateDbContextAsync();
        var snapshot = await db.WorkflowSnapshots.AsNoTracking().SingleOrDefaultAsync(s => s.InstanceId == instanceId);
        Assert.IsNotNull(snapshot, "the activation must write the missing snapshot");
        Assert.AreEqual(eventCount, snapshot.Version);
    }

    [TestMethod]
    public async Task StateRecovery_UnreadableSnapshot_RetriesTheReadInsteadOfReplaying()
    {
        // Arrange — a snapshot this build cannot read. Pre-1.0 there is no fallback for state from
        // older builds (fresh database), and a transient read error must not trigger a full replay.
        var workflow = (WorkflowDefinition)CreateSequentialWorkflow();
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId)
            .DeployVersion(workflow, "<placeholder/>");
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = grain.GetPrimaryKey();
        await grain.StartWorkflow(await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId).GetLatestDefinition());
        await grain.CompleteActivity("task1", new ExpandoObject());
        await ForceAllGrainDeactivation(instanceId);

        var dbFactory = GetSiloService<IDbContextFactory<FleanJournalDbContext>>();
        int eventCount;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            eventCount = (await JournalVersions(instanceId)).Count;
            await db.WorkflowSnapshots.Where(s => s.InstanceId == instanceId).ExecuteDeleteAsync();
            db.WorkflowSnapshots.Add(new WorkflowSnapshotEntity
            {
                InstanceId = instanceId, Version = eventCount, Payload = [0xFF, 0x00, 0x13], Timestamp = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Act — the call activates the grain, whose snapshot read keeps failing
        var call = grain.CompleteActivity("task2", new ExpandoObject());

        // Assert — Orleans retries the read instead of the grain replaying around it: the call
        // waits, and nothing is appended
        Assert.AreNotSame(call, await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(3))),
            "activation must not succeed on an unreadable snapshot");
        await using (var db = await dbFactory.CreateDbContextAsync())
            Assert.HasCount(eventCount, await JournalVersions(instanceId));

        // Once the snapshot is readable (here: removed), the retried read succeeds and the call
        // goes through
        await using (var db = await dbFactory.CreateDbContextAsync())
            await db.WorkflowSnapshots.Where(s => s.InstanceId == instanceId).ExecuteDeleteAsync();
        await call;
        var state = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsNotNull(state);
        Assert.IsTrue(state.IsCompleted);
    }

    [TestMethod]
    public async Task ReadModel_FailedWriteOfTheLastAppend_IsRedeliveredUntilItLands()
    {
        // Arrange — the projection write of the final append (WorkflowCompleted) fails twice;
        // no further append will come to carry it.
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        await grain.StartWorkflow(CreateSequentialWorkflow());
        await grain.CompleteActivity("task1", new ExpandoObject());
        await WaitForProjection(instanceId);
        FaultInjectingWorkflowStateProjection.FailNextWrites(instanceId, 2);

        // Act — the command succeeds: the append is the commit, the projection runs behind it
        await grain.CompleteActivity("task2", new ExpandoObject());

        // Assert — the projector rethrows, the stream redelivers, and the read model catches up
        // without another command
        await WaitForProjection(instanceId);
        await using (var check = await GetSiloService<IDbContextFactory<FleanCommandDbContext>>().CreateDbContextAsync())
            Assert.IsTrue((await check.WorkflowInstances.SingleAsync(s => s.Id == instanceId)).IsCompleted,
                "the failed projection write must be redelivered");
        Assert.IsGreaterThanOrEqualTo(3, FaultInjectingWorkflowStateProjection.WritesOf(instanceId).Count(w => w.IsCompleted));

        // ...and no batch was appended twice
        var versions = await JournalVersions(instanceId);
        CollectionAssert.AreEqual(Enumerable.Range(1, versions.Count).ToList(), versions);
        var journal = await GetSiloService<IEventStore>().ReadEventsAsync(instanceId, afterVersion: 0);
        Assert.AreEqual(1, journal.OfType<WorkflowCompleted>().Count(), "the completing batch was stored once");
    }

    [TestMethod]
    public async Task ReadModel_ManyInstances_AreProjectedThroughSharedBatches()
    {
        // Arrange
        var ids = Enumerable.Range(0, 30).Select(_ => Guid.NewGuid()).ToArray();
        var keys = ids.Select(id => id.ToString()).ToHashSet();

        // Act — started together, so their projections reach the silo's batcher together
        await Task.WhenAll(ids.Select(id =>
            Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(id).StartWorkflow(CreateSequentialWorkflow())));

        // Assert — every row is projected, and batches carried several of these instances at once
        await WaitForProjection(ids);
        await using (var db = await GetSiloService<IDbContextFactory<FleanCommandDbContext>>().CreateDbContextAsync())
            Assert.AreEqual(ids.Length, await db.WorkflowInstances.CountAsync(s => ids.Contains(s.Id) && s.IsStarted));
        var batches = FaultInjectingWorkflowStateProjection.AllBatches
            .Select(b => b.Count(keys.Contains))
            .Where(n => n > 0)
            .ToList();
        Assert.IsTrue(batches.Max() > 1, $"no batch held more than one of the instances: {string.Join(", ", batches)}");
        Assert.IsLessThan(ids.Length, batches.Count, "the projections were written one batch per instance");
    }

    [TestMethod]
    public async Task ReadModel_FailedBatch_EveryInstanceInItIsRedeliveredUntilItLands()
    {
        // Arrange — the first batch that carries several of these instances fails as a whole
        var ids = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var keys = ids.Select(id => id.ToString()).ToHashSet();
        FaultInjectingWorkflowStateProjection.FailFirstBatchOfSeveral(ids);

        // Act
        await Task.WhenAll(ids.Select(id =>
            Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(id).StartWorkflow(CreateSequentialWorkflow())));

        // Assert — every instance of the failed batch was written again, and every row caught up
        await WaitForProjection(ids);
        var failed = FaultInjectingWorkflowStateProjection.FailedBatchMembers
            .Single(b => b.Count(keys.Contains) >= 2);
        var members = ids.Where(id => failed.Contains(id.ToString())).ToList();
        foreach (var member in members)
            Assert.IsGreaterThanOrEqualTo(2, FaultInjectingWorkflowStateProjection.WritesOf(member).Count,
                $"instance {member} of the failed batch was not redelivered");
        await using var db = await GetSiloService<IDbContextFactory<FleanCommandDbContext>>().CreateDbContextAsync();
        Assert.AreEqual(ids.Length, await db.WorkflowInstances.CountAsync(s => ids.Contains(s.Id)));
    }

    [TestMethod]
    public async Task StateSnapshot_CarriesTheJournalVersion_FromTheGrainWhileRunning_ThenFromTheReadModel()
    {
        // Arrange
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = grain.GetPrimaryKey();
        await grain.StartWorkflow(CreateSequentialWorkflow());

        // Act — running: the grain answers with its exact state (#861)
        var live = await QueryService.GetStateSnapshot(instanceId);

        // Assert
        Assert.IsNotNull(live);
        Assert.IsFalse(live.IsFromReadModel);
        Assert.AreEqual((await JournalVersions(instanceId)).Max(), live.StateVersion);

        // Act — completed and projected: the read model answers, with the version it was projected to
        await grain.CompleteActivity("task1", new ExpandoObject());
        await grain.CompleteActivity("task2", new ExpandoObject());
        await WaitForProjection(instanceId);
        var stored = await QueryService.GetStateSnapshot(instanceId);

        // Assert
        Assert.IsNotNull(stored);
        Assert.IsTrue(stored.IsCompleted);
        Assert.IsTrue(stored.IsFromReadModel);
        Assert.AreEqual((await JournalVersions(instanceId)).Max(), stored.StateVersion);
    }

    [TestMethod]
    public async Task StateRecovery_ReadModelBehindJournal_IsRebuiltOnActivation()
    {
        // Arrange — the read-model row lost (a projection write that failed after its append)
        var workflow = (WorkflowDefinition)CreateSequentialWorkflow();
        await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId)
            .DeployVersion(workflow, "<placeholder/>");
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(Guid.NewGuid());
        var instanceId = grain.GetPrimaryKey();
        await grain.StartWorkflow(await Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId).GetLatestDefinition());
        await grain.CompleteActivity("task1", new ExpandoObject());
        await WaitForProjection(instanceId);
        await ForceAllGrainDeactivation(instanceId);

        var dbFactory = GetSiloService<IDbContextFactory<FleanCommandDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
            await db.WorkflowInstances.Where(s => s.Id == instanceId).ExecuteDeleteAsync();

        // Act — any call activates the grain; nothing is appended
        await grain.GetWorkflowInstanceId();

        // Assert — the activation asked the projector to rebuild the row from the journal
        await WaitForProjection(instanceId);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var row = await db.WorkflowInstances.SingleOrDefaultAsync(s => s.Id == instanceId);
            Assert.IsNotNull(row, "activation must get the read model rebuilt from the journal");
            Assert.IsTrue(row.IsStarted);
        }
        var state = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsNotNull(state);
        Assert.IsTrue(state.CompletedActivities.Any(a => a.ActivityId == "task1"));
        Assert.IsTrue(state.ActiveActivities.Any(a => a.ActivityId == "task2"));
    }

    [TestMethod]
    public async Task VersionTracking_EventCountMatchesExpected()
    {
        // Arrange
        var workflow = CreateSimpleWorkflow("es-simple-workflow");
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);

        // Act — SetWorkflow + StartWorkflow
        await grain.StartWorkflow(workflow);

        {
            var countAfterStart = (await JournalVersions(instanceId)).Count;
            Assert.IsTrue(countAfterStart > 0, "Events should be emitted after SetWorkflow + StartWorkflow");
        }

        // Act — Complete task
        await grain.CompleteActivity("task", new ExpandoObject());

        {
            var countAfterComplete = (await JournalVersions(instanceId)).Count;
            Assert.IsTrue(countAfterComplete > 0, "Events should exist after activity completion");

            // Verify events are ordered by version
            var versions = await JournalVersions(instanceId);

            // Versions should be contiguous starting from 1 (#833)
            for (int i = 0; i < versions.Count; i++)
            {
                Assert.AreEqual(i + 1, versions[i],
                    $"Event version at index {i} should be {i + 1} but was {versions[i]}");
            }
        }
    }

    [TestMethod]
    public async Task ExpandoObjectRoundTrip_VariablesSurviveEventStoreReplay()
    {
        // Arrange — workflow with a task that sets diverse variable types
        var workflow = CreateSimpleWorkflow("es-simple-workflow");
        var instanceId = Guid.NewGuid();
        var grain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        await grain.StartWorkflow(workflow);

        // Complete task with various types
        dynamic vars = new ExpandoObject();
        vars.intValue = 42;
        vars.stringValue = "hello world";
        vars.boolValue = true;
        vars.doubleValue = 3.14;
        await grain.CompleteActivity("task", (ExpandoObject)vars);

        // Record pre-deactivation variable state
        var preSnapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsNotNull(preSnapshot);
        Assert.IsTrue(preSnapshot.IsCompleted);

        var preVars = preSnapshot.VariableStates.First().Variables;

        // Act — deactivate and reactivate
        await ForceAllGrainDeactivation();
        var postGrain = Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId);
        await postGrain.GetWorkflowInstanceId();

        // Assert — variables survived round-trip
        var postSnapshot = await QueryService.GetStateSnapshot(instanceId);
        Assert.IsNotNull(postSnapshot);

        var postVars = postSnapshot.VariableStates.First().Variables;

        // Note: int may be deserialized as long, double as double — check values via ToString
        Assert.AreEqual(preVars["intValue"]?.ToString(), postVars["intValue"]?.ToString());
        Assert.AreEqual(preVars["stringValue"], postVars["stringValue"]);
        Assert.AreEqual(preVars["boolValue"]?.ToString(), postVars["boolValue"]?.ToString());
        Assert.AreEqual(preVars["doubleValue"]?.ToString(), postVars["doubleValue"]?.ToString());
    }

    // ── Workflow Builders ────────────────────────────────────────────────

    private static IWorkflowDefinition CreateSequentialWorkflow()
    {
        var start = new StartEvent("start");
        var task1 = new TaskActivity("task1");
        var task2 = new TaskActivity("task2");
        var end = new EndEvent("end");

        return new WorkflowDefinition
        {
            WorkflowId = "es-sequential-workflow",
            Activities = [start, task1, task2, end],
            SequenceFlows =
            [
                new SequenceFlow("seq1", start, task1),
                new SequenceFlow("seq2", task1, task2),
                new SequenceFlow("seq3", task2, end)
            ]
        };
    }

    private static IWorkflowDefinition CreateForkJoinWorkflow()
    {
        var start = new StartEvent("start");
        var fork = new ParallelGateway("fork", IsFork: true);
        var task1 = new TaskActivity("task1");
        var task2 = new TaskActivity("task2");
        var join = new ParallelGateway("join", IsFork: false);
        var end = new EndEvent("end");

        return new WorkflowDefinition
        {
            WorkflowId = "es-fork-join-workflow",
            Activities = [start, fork, task1, task2, join, end],
            SequenceFlows =
            [
                new SequenceFlow("seq1", start, fork),
                new SequenceFlow("seq2", fork, task1),
                new SequenceFlow("seq3", fork, task2),
                new SequenceFlow("seq4", task1, join),
                new SequenceFlow("seq5", task2, join),
                new SequenceFlow("seq6", join, end)
            ]
        };
    }

    /// <summary>The journaled event versions of an instance, in order, expanded from its batches.</summary>
    private async Task<List<int>> JournalVersions(Guid instanceId)
    {
        await using var db = await JournalDb();
        var batches = await db.WorkflowEventBatches.AsNoTracking()
            .Where(b => b.InstanceId == instanceId)
            .OrderBy(b => b.FirstVersion)
            .Select(b => new { b.FirstVersion, b.LastVersion })
            .ToListAsync();
        return batches.SelectMany(b => Enumerable.Range(b.FirstVersion, b.LastVersion - b.FirstVersion + 1)).ToList();
    }

    /// <summary>The journal store (batches and snapshots) — its own context since #879.</summary>
    private Task<FleanJournalDbContext> JournalDb() =>
        GetSiloService<IDbContextFactory<FleanJournalDbContext>>().CreateDbContextAsync();
}
