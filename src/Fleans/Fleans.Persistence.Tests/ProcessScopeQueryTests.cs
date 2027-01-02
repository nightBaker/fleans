using Fleans.Application;
using Fleans.Application.Grains;
using Fleans.Application.QueryModels;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Events;
using Fleans.Domain.Sequences;
using Fleans.Domain.States;
using Fleans.Persistence.PostgreSql;
using Fleans.Persistence.Tests.Infrastructure;
using Microsoft.Extensions.Options;
using NSubstitute;
using Sieve.Models;

namespace Fleans.Persistence.Tests;

/// <summary>
/// <see cref="ProcessScope"/> in <see cref="WorkflowQueryService"/> (#1269): what is outside the scope
/// is absent from every read, and counts cover the visible rows only.
/// </summary>
[TestClass]
[TestCategory("Postgres")]
public class ProcessScopeQueryTests : PersistenceTestBase
{
    // `_` and `%` are LIKE wildcards: "a_b-" must not match "axb-1", nor "a%-" match "abc-1".
    private static readonly string[] Keys = ["a_b-1", "a_b-2", "axb-1", "A_B-1", "a%-1", "abc-1", "billing"];

    private static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static string DefinitionId(string key) => $"{key}:1:20260101T000000.0000000Z";

    public static IEnumerable<object[]> Scopes()
    {
        foreach (var provider in new[] { PersistenceProvider.Sqlite, PersistenceProvider.Postgres })
        {
            yield return [provider, "", "", ""];
            yield return [provider, "billing", "", "billing"];
            yield return [provider, "billing,abc-1,unknown", "", "abc-1,billing"];
            yield return [provider, "", "a_b-", "a_b-1,a_b-2"];
            yield return [provider, "", "a%-", "a%-1"];
            yield return [provider, "billing", "a_b-,A_", "A_B-1,a_b-1,a_b-2,billing"];
        }
    }

    [TestMethod]
    [DynamicData(nameof(Scopes))]
    public async Task Lists_ShowAndCountOnlyTheScope(
        PersistenceProvider provider, string keys, string prefixes, string expectedKeys)
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var service = await SeededServiceAsync(fixture, provider);
        var scope = new ProcessScope(false, Split(keys), Split(prefixes));
        var expected = Split(expectedKeys);
        // A page of one row: the total must still be the whole visible set, and nothing else.
        var onePage = new PageRequest(1, 1);
        var all = new PageRequest(1, 100);

        // Act
        var definitions = await service.GetAllProcessDefinitions(all, scope);
        var groups = await service.GetProcessDefinitionGroups(all, scope);
        var tasks = await service.GetPendingUserTasks(null, null, all, scope);
        var assigned = await service.GetPendingUserTasks("alice", "managers", all, scope);
        var requests = await service.GetDeploymentRequests(scope);
        var messageStarts = await service.GetMessageStartEvents(all, scope);
        var signalStarts = await service.GetSignalStartEvents(all, scope);
        var conditionalStarts = await service.GetConditionalStartEvents(all, scope);
        var messages = await service.GetActiveMessageSubscriptions(all, scope);
        var signals = await service.GetActiveSignalSubscriptions(all, scope);
        var fingerprints = await service.GetVersionFingerprints(Keys, latestOnly: true, scope);

        // Assert
        AssertKeys(expected, definitions.Items.Select(d => d.ProcessDefinitionKey));
        AssertKeys(expected, groups.Items.Select(g => g.ProcessDefinitionKey));
        AssertKeys(expected, tasks.Items.Select(t => t.ProcessDefinitionKey));
        AssertKeys(expected, assigned.Items.Select(t => t.ProcessDefinitionKey));
        AssertKeys(expected, requests.Select(r => r.ProcessDefinitionKey));
        AssertKeys(expected, messageStarts.Items.Select(r => r.ProcessDefinitionKey));
        AssertKeys(expected, signalStarts.Items.Select(r => r.ProcessDefinitionKey));
        AssertKeys(expected, conditionalStarts.Items.Select(r => r.ProcessDefinitionKey));
        AssertKeys(expected, messages.Items.Select(r => r.ActivityId));
        AssertKeys(expected, signals.Items.Select(r => r.ActivityId));
        AssertKeys(expected, fingerprints.Select(f => f.ProcessDefinitionKey));

        int[] totals =
        [
            (await service.GetAllProcessDefinitions(onePage, scope)).TotalCount,
            (await service.GetProcessDefinitionGroups(onePage, scope)).TotalCount,
            (await service.GetPendingUserTasks(null, null, onePage, scope)).TotalCount,
            (await service.GetMessageStartEvents(onePage, scope)).TotalCount,
            (await service.GetActiveMessageSubscriptions(onePage, scope)).TotalCount,
            (await service.GetActiveSignalSubscriptions(onePage, scope)).TotalCount,
        ];
        Assert.IsTrue(totals.All(t => t == expected.Count), string.Join(",", totals));
    }

    [TestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task ReadsOfOneItem_OutsideTheScope_AreAbsent(PersistenceProvider provider)
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var service = await SeededServiceAsync(fixture, provider);
        var instanceId = Id("billing");

        foreach (var (scope, visible) in new[]
                 {
                     (ProcessScope.All, true),
                     (new ProcessScope(false, ["billing"], []), true),
                     (new ProcessScope(false, ["Billing"], ["a"]), false),
                     (ProcessScope.None, false),
                 })
        {
            // Act + Assert
            Assert.AreEqual(visible, await service.IsInstanceInScope(instanceId, scope));
            Assert.AreEqual(visible, await service.GetStateSnapshot(instanceId, scope) is not null);
            Assert.AreEqual(visible, await service.GetBpmnXml(instanceId, scope) is not null);
            Assert.AreEqual(visible, await service.GetUserTask(instanceId, scope) is not null);
            Assert.AreEqual(visible, await service.UserTaskExists(instanceId, scope));
            Assert.AreEqual(visible, (await service.GetActiveUserTasksForWorkflow(instanceId, scope)).Count == 1);
            Assert.AreEqual(visible, await service.GetDeploymentRequest(instanceId, scope) is not null);
            Assert.AreEqual(visible ? 1 : 0, await service.GetMaxVersionByKeyAsync("billing", scope));
            Assert.AreEqual(visible, await service.GetProcessDefinitionId("billing", 1, scope) is not null);
            Assert.AreEqual(visible, await service.GetBpmnXmlByKey("billing", scope) is not null);
            Assert.AreEqual(visible, await service.GetBpmnXmlByKeyAndVersion("billing", 1, scope) is not null);
            Assert.AreEqual(visible ? 1 : 0, (await service.GetInstancesByKey("billing", new PageRequest(), scope)).TotalCount);
            Assert.AreEqual(visible ? 1 : 0, (await service.GetInstancesByKeyAndVersion("billing", 1, new PageRequest(), scope)).TotalCount);
        }
    }

    [TestMethod]
    [DataRow(false, DisplayName = "No row yet")]
    [DataRow(true, DisplayName = "Running: the row exists, the grain answers")]
    public async Task InstanceServedByItsGrain_IsCheckedToo(bool projected)
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(PersistenceProvider.Sqlite);
        var instanceId = Guid.NewGuid();
        var grain = Substitute.For<IWorkflowInstanceGrain>();
        grain.GetStateSnapshot().Returns(ValueTask.FromResult(new InstanceStateSnapshot(
            ["task1"], [], true, false, false, false, [], [], [], [],
            DefinitionId("billing"), At, null, null, null, StateVersion: 3, IsFromReadModel: false)));
        var grains = Substitute.For<IGrainFactory>();
        grains.GetGrain<IWorkflowInstanceGrain>(instanceId, null).Returns(grain);
        var service = Service(fixture, PersistenceProvider.Sqlite, grains);
        if (projected)
        {
            await using var db = fixture.CommandFactory.CreateDbContext();
            AddDefinition(db, "billing");
            AddInstance(db, instanceId, "billing", isCompleted: false);
            await db.SaveChangesAsync();
        }
        var mine = new ProcessScope(false, [], ["bill"]);
        var others = new ProcessScope(false, ["orders"], []);

        // Act + Assert
        Assert.IsNotNull(await service.GetStateSnapshot(instanceId, mine));
        Assert.IsTrue(await service.IsInstanceInScope(instanceId, mine));
        Assert.IsNull(await service.GetStateSnapshot(instanceId, others));
        Assert.IsNull(await service.GetBpmnXml(instanceId, others));
        Assert.IsFalse(await service.IsInstanceInScope(instanceId, others));
    }

    private static List<string> Split(string values) =>
        values.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

    private static void AssertKeys(List<string> expected, IEnumerable<string> actual) =>
        CollectionAssert.AreEquivalent(expected, actual.ToList());

    // One id per key, shared by the key's instance, user task and deployment request.
    private static Guid Id(string key) => new(Array.IndexOf(Keys, key) + 1, 0, 0, new byte[8]);

    private static IWorkflowQueryService Service(
        IPersistenceTestFixture fixture, PersistenceProvider provider, IGrainFactory? grains = null) =>
        new WorkflowQueryService(
            fixture.QueryFactory,
            new ApplicationSieveProcessor(Options.Create(new SieveOptions { DefaultPageSize = 20, MaxPageSize = 100 })),
            provider == PersistenceProvider.Postgres ? new PostgresUserTaskFilterStrategy() : new InMemoryUserTaskFilterStrategy(),
            grains ?? Substitute.For<IGrainFactory>(),
            Substitute.For<IEventStore>());

    private static async Task<IWorkflowQueryService> SeededServiceAsync(
        IPersistenceTestFixture fixture, PersistenceProvider provider)
    {
        await using var db = fixture.CommandFactory.CreateDbContext();
        db.SignalCorrelations.Add(new SignalCorrelationState { SignalName = "s" });
        foreach (var key in Keys)
        {
            var id = Id(key);
            AddDefinition(db, key);
            AddInstance(db, id, key, isCompleted: true);
            db.UserTasks.Add(new UserTaskState
            {
                ActivityInstanceId = id,
                WorkflowInstanceId = id,
                ActivityId = "task",
                Assignee = "alice",
                CandidateGroups = ["managers"],
                CreatedAt = At,
                ProcessDefinitionKey = key,
            });
            db.DeploymentRequests.Add(new DeploymentRequestState { Id = id, ProcessDefinitionKey = key, RequestedAt = At });
            db.MessageStartEventRegistrations.Add(new MessageStartEventRegistration("m", key));
            db.SignalStartEventRegistrations.Add(new SignalStartEventRegistration("s", key));
            db.ConditionalStartEventListeners.Add(new ConditionalStartEventListenerState
            {
                Key = key, ProcessDefinitionKey = key, ActivityId = "c", ConditionExpression = "true", IsRegistered = true,
            });
            // Subscription rows are listed without their process, so the activity id carries it here.
            db.MessageCorrelations.Add(new MessageCorrelationState { Key = $"m/{id:N}" });
            db.MessageSubscriptions.Add(new MessageSubscription(id, key, id, "c") { MessageName = $"m/{id:N}", ProcessDefinitionKey = key });
            db.SignalSubscriptions.Add(new SignalSubscription(id, key, id) { SignalName = "s", ProcessDefinitionKey = key });
        }
        await db.SaveChangesAsync();
        return Service(fixture, provider);
    }

    private static void AddDefinition(FleanCommandDbContext db, string key)
    {
        var start = new StartEvent("start");
        var end = new EndEvent("end");
        ProcessDefinitionListColumns.Write(db.ProcessDefinitions.Add(new ProcessDefinition
        {
            ProcessDefinitionId = DefinitionId(key),
            ProcessDefinitionKey = key,
            Version = 1,
            DeployedAt = At,
            BpmnXml = "<bpmn/>",
            Workflow = new WorkflowDefinition
            {
                WorkflowId = key,
                ProcessDefinitionId = DefinitionId(key),
                Activities = [start, end],
                SequenceFlows = [new SequenceFlow("f", start, end)],
            },
        }));
    }

    private static void AddInstance(FleanCommandDbContext db, Guid id, string key, bool isCompleted)
    {
        var entry = db.WorkflowInstances.Add(new WorkflowInstanceState());
        entry.Property(e => e.Id).CurrentValue = id;
        entry.Property(e => e.IsStarted).CurrentValue = true;
        entry.Property(e => e.IsCompleted).CurrentValue = isCompleted;
        entry.Property(e => e.ProcessDefinitionId).CurrentValue = DefinitionId(key);
        entry.Property(e => e.CreatedAt).CurrentValue = At;
    }
}
