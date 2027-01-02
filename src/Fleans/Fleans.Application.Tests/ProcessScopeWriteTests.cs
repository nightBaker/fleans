using System.Dynamic;
using Fleans.Application.Deployments;
using Fleans.Application.Grains;
using Fleans.Application.InstanceMigration;
using Fleans.Application.QueryModels;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.InstanceMigration;
using Fleans.Domain.Sequences;
using Fleans.Domain.States;

namespace Fleans.Application.Tests;

/// <summary>
/// #1269 — what a caller whose roles cover only <c>orders-*</c> can write, next to a <c>billing</c>
/// process of another team that uses the same message, signal and condition.
/// </summary>
[TestClass]
public class ProcessScopeWriteTests : WorkflowTestBase
{
    // Unique per test: the tests' clusters share one in-memory database.
    private readonly string _run = Guid.NewGuid().ToString("N");

    private string Orders => $"orders-{_run}-eu";
    private string OrdersConditional => $"orders-{_run}-cond";
    private string Billing => $"billing-{_run}";
    private string BillingConditional => $"billing-{_run}-cond";
    private string Message => $"paid-{_run}";
    private string Signal => $"alarm-{_run}";

    private ProcessScope OrdersOnly => new(false, [], [$"orders-{_run}-"]);

    private IWorkflowCommandService Commands => GetSiloService<IWorkflowCommandService>();

    [TestMethod]
    public async Task Start_OutsideTheScope_IsRefused_WhetherOrNotTheProcessExists()
    {
        // Arrange
        await Deploy(Waiting(Orders));
        var billing = await Deploy(Waiting(Billing));

        // Act
        var started = await Commands.StartWorkflow(Orders, OrdersOnly);
        var byKey = await Refused(() => Commands.StartWorkflow(Billing, OrdersOnly));
        var unknown = await Refused(() => Commands.StartWorkflow("nobody", OrdersOnly));
        var byVersion = await Refused(() => Commands.StartWorkflowByProcessDefinitionId(billing.ProcessDefinitionId, OrdersOnly));

        // Assert
        Assert.AreNotEqual(Guid.Empty, started);
        Assert.AreEqual(Billing, byKey);
        Assert.AreEqual("nobody", unknown);
        Assert.AreEqual(Billing, byVersion);
    }

    [TestMethod]
    public async Task CompleteAndFail_AnInstanceOutsideTheScope_AnswerLikeAnUnknownId_AndChangeNothing()
    {
        // Arrange
        await Deploy(Waiting(Billing, new TaskActivity("wait")));
        var foreign = await Commands.StartWorkflow(Billing);
        var waiting = (await WaitForCondition(foreign, s => s.ActiveActivities.Count == 1)).ActiveActivities.Single();
        var unknown = Guid.NewGuid();

        // Act
        var complete = await NotFound(() => Commands.CompleteActivity(foreign, "wait", new ExpandoObject(), OrdersOnly));
        var completeOne = await NotFound(() => Commands.CompleteActivity(foreign, "wait", waiting.ActivityInstanceId, new ExpandoObject(), OrdersOnly));
        var fail = await NotFound(() => Commands.FailActivity(foreign, "wait", waiting.ActivityInstanceId, "E", "e", null, OrdersOnly));
        var completeUnknown = await NotFound(() => Commands.CompleteActivity(unknown, "wait", new ExpandoObject(), OrdersOnly));
        var unknownToAll = await Assert.ThrowsExactlyAsync<KeyNotFoundException>(
            () => Commands.CompleteActivity(unknown, "wait", new ExpandoObject()));

        // Assert — one message for both, the one an unknown id gives everyone
        Assert.AreEqual(unknownToAll.Message, completeUnknown);
        Assert.AreEqual(completeUnknown, complete.Replace(foreign.ToString(), unknown.ToString()));
        Assert.AreEqual(complete, completeOne);
        Assert.AreEqual(complete, fail);
        Assert.HasCount(1, (await QueryService.GetStateSnapshot(foreign))!.ActiveActivities);
    }

    [TestMethod]
    public async Task CompleteActivity_InsideTheScope_Completes()
    {
        // Arrange
        await Deploy(Waiting(Orders, new TaskActivity("wait")));
        var instanceId = await Commands.StartWorkflow(Orders, OrdersOnly);
        await WaitForCondition(instanceId, s => s.ActiveActivities.Count == 1);

        // Act
        await Commands.CompleteActivity(instanceId, "wait", new ExpandoObject(), OrdersOnly);

        // Assert
        Assert.IsTrue((await PollForNoActiveActivities(instanceId))!.IsCompleted);
    }

    [TestMethod]
    public async Task Message_ToASubscriberOutsideTheScope_IsNotDelivered_AndItKeepsWaiting()
    {
        // Arrange
        await Deploy(Waiting(Billing));
        var foreign = await StartAndWait(Billing, "o-1");

        // Act
        var scoped = await Commands.SendMessage(Message, "o-1", new ExpandoObject(), OrdersOnly);
        var nobody = await Commands.SendMessage(Message, "o-none", new ExpandoObject(), OrdersOnly);
        var unscoped = await Commands.SendMessage(Message, "o-1", new ExpandoObject());

        // Assert
        Assert.AreEqual(nobody, scoped);
        Assert.IsFalse(scoped.Delivered);
        CollectionAssert.AreEqual(new[] { foreign }, unscoped.WorkflowInstanceIds);
    }

    [TestMethod]
    public async Task Message_ToASubscriberOutsideTheScope_WhileItsOwnDeliveryIsInFlight_IsNotDelivered()
    {
        // Arrange
        await Deploy(Waiting(Billing));
        var foreign = await StartAndWait(Billing, "o-2");
        SendMessageResult? during = null;
        MessageDeliveryFaults.FailNextDeliveryBeforeApply(foreign,
            during: async () => during = await Commands.SendMessage(Message, "o-2", new ExpandoObject(), OrdersOnly),
            error: () => new TimeoutException("Injected failure before apply"));

        // Act
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => Commands.SendMessage(Message, "o-2", new ExpandoObject()));

        // Assert — not "Concurrent delivery" (409), which would reveal the subscriber
        Assert.IsNotNull(during);
        Assert.IsFalse(during.Delivered);
    }

    [TestMethod]
    public async Task Message_InsideTheScope_IsDelivered()
    {
        // Arrange
        await Deploy(Waiting(Orders));
        var own = await StartAndWait(Orders, "o-3");

        // Act
        var result = await Commands.SendMessage(Message, "o-3", new ExpandoObject(), OrdersOnly);

        // Assert
        Assert.IsTrue(result.Correlated);
        CollectionAssert.AreEqual(new[] { own }, result.WorkflowInstanceIds);
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Plain send")]
    [DataRow("req-1", DisplayName = "Send with an idempotency key")]
    public async Task MessageStartEvents_StartOnlyTheProcessesInTheScope(string? idempotencyKey)
    {
        // Arrange
        await Deploy(StartedBy(Orders, new MessageStartEvent("start", "msg")));
        await Deploy(StartedBy(Billing, new MessageStartEvent("start", "msg")));

        // Act
        var result = await Commands.SendMessage(Message, null, new ExpandoObject(), OrdersOnly, idempotencyKey: idempotencyKey);

        // Assert
        Assert.AreEqual(Orders, await ProcessOf(result.WorkflowInstanceIds!.Single()));
    }

    [TestMethod]
    public async Task IdempotencyKey_OfASendToAProcessOutsideTheScope_IsRefusedWithoutItsIds()
    {
        // Arrange — one key recorded a correlated delivery, the other the starts of both processes
        await Deploy(Waiting(Billing));
        var foreign = await StartAndWait(Billing, "o-4");
        await Commands.SendMessage(Message, "o-4", new ExpandoObject(), idempotencyKey: "correlated");
        await Deploy(StartedBy(Orders, new MessageStartEvent("start", "msg")));
        await Deploy(StartedBy(Billing, new MessageStartEvent("start", "msg")));
        var started = await Commands.SendMessage(Message, null, new ExpandoObject(), idempotencyKey: "started");
        Assert.HasCount(2, started.WorkflowInstanceIds!);

        // Act
        var correlated = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => Commands.SendMessage(Message, "o-4", new ExpandoObject(), OrdersOnly, idempotencyKey: "correlated"));
        var mixed = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => Commands.SendMessage(Message, null, new ExpandoObject(), OrdersOnly, idempotencyKey: "started"));
        var repeated = await Commands.SendMessage(Message, null, new ExpandoObject(), idempotencyKey: "started");

        // Assert — and the record still answers the callers it belongs to
        Assert.AreEqual("The idempotency key is already in use.", correlated.Message);
        Assert.AreEqual(correlated.Message, mixed.Message);
        CollectionAssert.AreEquivalent(started.WorkflowInstanceIds, repeated.WorkflowInstanceIds);
    }

    [TestMethod]
    public async Task Signal_ReachesTheScopeOnly_AndTheOthersReceiveTheNextBroadcast()
    {
        // Arrange — enough instances that some share a bucket
        await Deploy(WaitingForSignal(Orders));
        await Deploy(WaitingForSignal(Billing));
        var own = new List<Guid>();
        var foreign = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            own.Add(await Commands.StartWorkflow(Orders));
            foreign.Add(await Commands.StartWorkflow(Billing));
        }
        foreach (var id in own.Concat(foreign))
            await WaitForCondition(id, s => s.ActiveActivities.Any(a => a.ActivityId == "wait"));

        // Act
        var scoped = await Commands.SendSignal(Signal, OrdersOnly);
        foreach (var id in own)
            await WaitForCondition(id, s => s.IsCompleted);
        var stillWaiting = (await Task.WhenAll(foreign.Select(id => QueryService.GetStateSnapshot(id)))).Count(s => !s!.IsCompleted);
        var again = await Commands.SendSignal(Signal, OrdersOnly);
        var unscoped = await Commands.SendSignal(Signal);

        // Assert
        Assert.AreEqual(6, scoped.DeliveredCount);
        Assert.AreEqual(6, stillWaiting);
        Assert.AreEqual(0, again.DeliveredCount);
        Assert.AreEqual(6, unscoped.DeliveredCount);
        foreach (var id in foreign)
            await WaitForCondition(id, s => s.IsCompleted);
    }

    [TestMethod]
    public async Task SignalAndConditionalStartEvents_StartOnlyTheProcessesInTheScope()
    {
        // Arrange
        await Deploy(StartedBy(Orders, new SignalStartEvent("start", "sig")));
        await Deploy(StartedBy(Billing, new SignalStartEvent("start", "sig")));
        await Deploy(StartedBy(OrdersConditional, new ConditionalStartEvent("start", "true")));
        await Deploy(StartedBy(BillingConditional, new ConditionalStartEvent("start", "true")));

        // Act
        var signal = await Commands.SendSignal(Signal, OrdersOnly);
        var conditions = await Commands.EvaluateConditions(null, new ExpandoObject(), OrdersOnly);
        var named = await Refused(() => Commands.EvaluateConditions(BillingConditional, new ExpandoObject(), OrdersOnly));

        // Assert
        Assert.AreEqual(Orders, await ProcessOf(signal.WorkflowInstanceIds!.Single()));
        Assert.AreEqual(OrdersConditional, await ProcessOf(conditions.StartedInstanceIds.Single()));
        Assert.AreEqual(BillingConditional, named);
    }

    [TestMethod]
    public async Task DeployDisableEnable_OutsideTheScope_AreRefused()
    {
        // Arrange
        await Deploy(Waiting(Billing));

        // Act
        var deployed = await Commands.DeployWorkflow(Waiting(Orders), "<orders/>", OrdersOnly);
        var deploy = await Refused(() => Commands.DeployWorkflow(Waiting(Billing), "<billing/>", OrdersOnly));
        var disable = await Refused(() => Commands.DisableProcess(Billing, OrdersOnly));
        var enable = await Refused(() => Commands.EnableProcess(Billing, OrdersOnly));
        var disabled = await Commands.DisableProcess(Orders, OrdersOnly);

        // Assert
        Assert.AreEqual(Orders, deployed.ProcessDefinitionKey);
        Assert.AreEqual(Billing, deploy);
        Assert.AreEqual(Billing, disable);
        Assert.AreEqual(Billing, enable);
        Assert.IsFalse(disabled.IsActive);
        Assert.AreEqual(1, await QueryService.GetMaxVersionByKeyAsync(Billing, ProcessScope.All));
    }

    [TestMethod]
    public async Task Migrate_TouchesOnlyInstancesInTheScope()
    {
        // Arrange
        var orders1 = await Deploy(Waiting(Orders, new UserTask("wait", null, [], [], null)));
        var billing1 = await Deploy(Waiting(Billing, new UserTask("wait", null, [], [], null)));
        var own = await Commands.StartWorkflowByProcessDefinitionId(orders1.ProcessDefinitionId);
        var foreign = await Commands.StartWorkflowByProcessDefinitionId(billing1.ProcessDefinitionId);
        var orders2 = await Deploy(Waiting(Orders, new UserTask("wait", null, [], [], null)));
        var unknown = Guid.NewGuid();
        var service = GetSiloService<IInstanceMigrationService>();
        var request = new InstanceMigrationRequest([own, foreign, unknown], null, orders2.ProcessDefinitionId);

        // Act
        var batch = await service.MigrateAsync(request, OrdersOnly);
        var single = await NotFound(() => service.MigrateInstanceAsync(foreign, request, OrdersOnly));
        var target = await Refused(() => service.MigrateAsync(request with { TargetProcessDefinitionId = billing1.ProcessDefinitionId }, OrdersOnly));
        var singleTarget = await Refused(() => service.MigrateInstanceAsync(own, request with { TargetProcessDefinitionId = billing1.ProcessDefinitionId }, OrdersOnly));
        var source = await Refused(() => service.MigrateAsync(
            new InstanceMigrationRequest(null, billing1.ProcessDefinitionId, orders2.ProcessDefinitionId), OrdersOnly));

        // Assert — the foreign instance reads like the unknown one, without its version
        var byId = batch.Results.ToDictionary(r => r.InstanceId);
        Assert.AreEqual(InstanceMigrationOutcome.Migrated, byId[own].Outcome);
        Assert.AreEqual(
            byId[unknown].ToString().Replace(unknown.ToString(), "id"),
            byId[foreign].ToString().Replace(foreign.ToString(), "id"));
        Assert.IsNull(byId[foreign].SourceProcessDefinitionId);
        Assert.AreEqual(byId[foreign].Error, single);
        CollectionAssert.AreEquivalent(new[] { foreign, unknown }, batch.NotInScope.ToList());
        Assert.AreEqual(Billing, target);
        Assert.AreEqual(Billing, singleTarget);
        Assert.AreEqual(Billing, source);
    }

    private static async Task<string> Refused(Func<Task> write) =>
        (await Assert.ThrowsExactlyAsync<ProcessOutsideScopeException>(write)).ProcessDefinitionKey;

    private static async Task<string> NotFound(Func<Task> write) =>
        (await Assert.ThrowsExactlyAsync<IdOutsideScopeException>(write)).Message;

    private Task<ProcessDefinitionSummary> Deploy(WorkflowDefinition workflow) =>
        Cluster.GrainFactory.GetGrain<IProcessDefinitionGrain>(workflow.WorkflowId).DeployVersion(workflow, $"<xml id='{Guid.NewGuid()}'/>");

    private async Task<Guid> StartAndWait(string processKey, string orderId)
    {
        var variables = new ExpandoObject();
        ((IDictionary<string, object?>)variables)["orderId"] = orderId;
        var id = await Commands.StartWorkflow(processKey, variables);
        await WaitForCondition(id, s => s.ActiveActivities.Any(a => a.ActivityId == "wait"));
        return id;
    }

    private async Task<string> ProcessOf(Guid instanceId) =>
        ProcessDefinition.ExtractKeyFromId((await QueryService.GetStateSnapshot(instanceId))!.ProcessDefinitionId!);

    // start → wait → end; waits for the message keyed by orderId unless told otherwise.
    private WorkflowDefinition Waiting(string processKey, Activity? wait = null) =>
        Linear(processKey, new StartEvent("start"), wait ?? new MessageIntermediateCatchEvent("wait", "msg"));

    private WorkflowDefinition WaitingForSignal(string processKey) =>
        Waiting(processKey, new SignalIntermediateCatchEvent("wait", "sig"));

    // A start event, then a task that keeps the instance running.
    private WorkflowDefinition StartedBy(string processKey, Activity start) =>
        Linear(processKey, start, new TaskActivity("wait"));

    private WorkflowDefinition Linear(string processKey, Activity start, Activity wait)
    {
        var end = new EndEvent("end");
        return new WorkflowDefinition
        {
            WorkflowId = processKey,
            Activities = [start, wait, end],
            SequenceFlows = [new SequenceFlow("f1", start, wait), new SequenceFlow("f2", wait, end)],
            Messages = [new MessageDefinition("msg", Message, "= orderId")],
            Signals = [new SignalDefinition("sig", Signal)],
        };
    }
}
