using Fleans.Application.Grains;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;
using Fleans.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Storage;
using Orleans.TestingHost;
using System.Dynamic;

namespace Fleans.Application.Tests;

/// <summary>
/// #1269 — subscriptions, user tasks and recorded message sends store the process they belong to,
/// which process roles are checked against.
/// </summary>
[TestClass]
public class ProcessKeyStorageTests : WorkflowTestBase
{
    protected override void ConfigureCluster(TestClusterBuilder builder) =>
        builder.AddSiloBuilderConfigurator<CorrelationStorageConfigurator>();

    // The production storages instead of the base class's in-memory ones, so the tests can read the rows.
    private sealed class CorrelationStorageConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder) => siloBuilder.ConfigureServices(services =>
        {
            services.AddKeyedSingleton<IGrainStorage>(GrainStorageNames.MessageCorrelations,
                (sp, _) => new EfCoreMessageCorrelationGrainStorage(
                    sp.GetRequiredService<IDbContextFactory<FleanCommandDbContext>>()));
            services.AddKeyedSingleton<IGrainStorage>(GrainStorageNames.SignalCorrelations,
                (sp, _) => new EfCoreSignalCorrelationGrainStorage(
                    sp.GetRequiredService<IDbContextFactory<FleanCommandDbContext>>()));
        });
    }

    [TestMethod]
    public async Task WaitingUserTaskWithBoundaries_StoresTheProcessKeyInEveryRow()
    {
        // Arrange & Act
        var run = await StartWaiting();

        // Assert
        await using var db = await CreateDb();
        var task = await db.UserTasks.SingleAsync(t => t.WorkflowInstanceId == run.InstanceId);
        var message = await db.MessageSubscriptions.SingleAsync(s => s.WorkflowInstanceId == run.InstanceId);
        var signal = await db.SignalSubscriptions.SingleAsync(s => s.WorkflowInstanceId == run.InstanceId);
        Assert.AreEqual(run.ProcessKey, task.ProcessDefinitionKey);
        Assert.AreEqual(run.ProcessKey, message.ProcessDefinitionKey);
        Assert.AreEqual(run.ProcessKey, signal.ProcessDefinitionKey);
    }

    [TestMethod]
    public async Task SignalSubscriptionRestoredAfterAFailedDelivery_KeepsTheProcessKey()
    {
        // Arrange
        var run = await StartWaiting();
        SignalDeliveryFaults.FailNextDeliveries(run.InstanceId, 1);

        // Act — the broadcast takes the subscription, the delivery fails and puts it back
        Assert.AreEqual(1, await BroadcastSignal(run.Name));

        // Assert
        var deadline = DateTime.UtcNow.AddSeconds(10);
        string? key = null;
        while (key is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            await using var db = await CreateDb();
            key = await db.SignalSubscriptions.Where(s => s.WorkflowInstanceId == run.InstanceId)
                .Select(s => s.ProcessDefinitionKey).SingleOrDefaultAsync();
        }
        Assert.AreEqual(run.ProcessKey, key);
    }

    [TestMethod]
    public async Task CorrelatedSendWithAnIdempotencyKey_RecordsTheReceiversProcess()
    {
        // Arrange
        var run = await StartWaiting();

        // Act
        var result = await GetSiloService<IWorkflowCommandService>().SendMessage(
            run.Name, run.Name, new ExpandoObject(), idempotencyKey: "req-1");

        // Assert
        Assert.IsTrue(result.Correlated);
        await using var db = await CreateDb();
        var record = await db.MessageDeduplications.SingleAsync(
            d => d.Key == MessageDeduplicationKey.Build(run.Name, "req-1"));
        Assert.AreEqual(run.InstanceId, record.CorrelatedInstanceId);
        Assert.AreEqual(run.ProcessKey, record.CorrelatedProcessDefinitionKey);
    }

    private Task<FleanCommandDbContext> CreateDb() =>
        GetSiloService<IDbContextFactory<FleanCommandDbContext>>().CreateDbContextAsync();

    // start → user task with a message and a signal boundary, both named Name (also the correlation value).
    private async Task<(Guid InstanceId, string ProcessKey, string Name)> StartWaiting()
    {
        var name = "process-key-" + Guid.NewGuid().ToString("N");
        var processKey = "orders-" + name;
        var start = new StartEvent("start");
        var approve = new UserTask("approve", "john", [], [], null);
        var onMessage = new MessageBoundaryEvent("onMessage", "approve", "msg");
        var onSignal = new SignalBoundaryEvent("onSignal", "approve", "sig");
        var end = new EndEvent("end");
        var workflow = new WorkflowDefinition
        {
            WorkflowId = processKey,
            Activities = [start, approve, onMessage, onSignal, end],
            SequenceFlows =
            [
                new SequenceFlow("f1", start, approve),
                new SequenceFlow("f2", approve, end),
                new SequenceFlow("f3", onMessage, end),
                new SequenceFlow("f4", onSignal, end),
            ],
            Messages = [new MessageDefinition("msg", name, "orderId")],
            Signals = [new SignalDefinition("sig", name)],
        };
        var variables = new ExpandoObject();
        ((IDictionary<string, object?>)variables)["orderId"] = name;
        var instanceId = Guid.NewGuid();
        await Cluster.GrainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId)
            .StartWorkflow(workflow, variables: variables);
        await WaitForCondition(instanceId, s => s.ActiveActivities.Any(a => a.ActivityId == "approve"));
        return (instanceId, processKey, name);
    }
}
