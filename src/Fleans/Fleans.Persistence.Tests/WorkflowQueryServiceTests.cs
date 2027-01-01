using Fleans.Domain.Events;
using System.Dynamic;
using Fleans.Application;
using Fleans.Application.Grains;
using Fleans.Application.QueryModels;
using Fleans.Domain;
using Fleans.Domain.Activities;
using Fleans.Domain.Sequences;
using Fleans.Domain.States;
using Fleans.Persistence;
using Fleans.Persistence.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Sieve.Models;
using Sieve.Services;

namespace Fleans.Persistence.Tests;

[TestClass]
[TestCategory("Postgres")]
public class WorkflowQueryServiceTests : PersistenceTestBase
{
    private static (IWorkflowQueryService Service, IDbContextFactory<FleanCommandDbContext> CommandFactory)
        BuildService(IPersistenceTestFixture fixture, PersistenceProvider provider = PersistenceProvider.Sqlite, IGrainFactory? grainFactory = null)
    {
        var sieveOptions = Options.Create(new SieveOptions
        {
            DefaultPageSize = 20,
            MaxPageSize = 100
        });
        ISieveProcessor sieveProcessor = new ApplicationSieveProcessor(sieveOptions);
        IUserTaskFilterStrategy filterStrategy = provider == PersistenceProvider.Postgres
            ? new Fleans.Persistence.PostgreSql.PostgresUserTaskFilterStrategy()
            : new InMemoryUserTaskFilterStrategy();
        var service = new WorkflowQueryService(fixture.QueryFactory, sieveProcessor, filterStrategy, grainFactory ?? Substitute.For<IGrainFactory>(), Substitute.For<IEventStore>());
        return (service, fixture.CommandFactory);
    }

    // ─────────────────────────────────────────────────
    // GetStateSnapshot — a completed instance is read from the read model; a running one from its grain
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetStateSnapshot_RunningInstance_IsServedByItsGrain(PersistenceProvider provider)
    {
        // Arrange — a running instance's row, and a grain that answers for it
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var instanceId = Guid.NewGuid();
        var fromGrain = GrainSnapshot(started: true);
        var (service, commandFactory) = BuildService(fixture, provider, GrainFactoryAnswering(instanceId, fromGrain));
        using var db = commandFactory.CreateDbContext();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);

        // Act
        var result = await service.GetStateSnapshot(instanceId, ProcessScope.All);

        // Assert
        Assert.AreSame(fromGrain, result);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetStateSnapshot_NotProjectedYet_IsServedByItsGrain(PersistenceProvider provider)
    {
        // Arrange — the projector runs behind the journal (#861): no row yet
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var instanceId = Guid.NewGuid();
        var fromGrain = GrainSnapshot(started: true);
        var (service, _) = BuildService(fixture, provider, GrainFactoryAnswering(instanceId, fromGrain));

        // Act
        var result = await service.GetStateSnapshot(instanceId, ProcessScope.All);

        // Assert
        Assert.AreSame(fromGrain, result);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetStateSnapshot_ReturnsNull_WhenInstanceDoesNotExist(PersistenceProvider provider)
    {
        // Arrange — no row, and the grain was never started
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var instanceId = Guid.NewGuid();
        var (service, _) = BuildService(fixture, provider, GrainFactoryAnswering(instanceId, GrainSnapshot(started: false)));

        // Act
        var result = await service.GetStateSnapshot(instanceId, ProcessScope.All);

        // Assert
        Assert.IsNull(result);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task ReadModelReads_CarryTheVersionTheRowWasProjectedTo(PersistenceProvider provider)
    {
        // Arrange — a completed instance's row, projected up to journal version 42 (#861)
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);
        using var db = commandFactory.CreateDbContext();
        await SeedProcessDefinition(db, "versioned:1:ts", "versioned", 1);
        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, processDefinitionId: "versioned:1:ts",
            isStarted: true, isCompleted: true, projectedVersion: 42);

        // Act
        var snapshot = await service.GetStateSnapshot(instanceId, ProcessScope.All);
        var listed = await service.GetInstancesByKey("versioned", new PageRequest(), ProcessScope.All);

        // Assert
        Assert.IsNotNull(snapshot);
        Assert.IsTrue(snapshot.IsFromReadModel);
        Assert.AreEqual(42, snapshot.StateVersion);
        Assert.AreEqual(42, listed.Items.Single().StateVersion);
    }

    // ─────────────────────────────────────────────────
    // FindOpenDeploymentRequest — a sync finds the request it already opened for the same XML (#1230)
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task FindOpenDeploymentRequest_ReturnsTheOldestPendingRequestForTheSameXmlAndFlag(PersistenceProvider provider)
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);
        var at = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        const string xml = "<definitions id='open-a'/>";
        var oldest = OpenRequest(xml, deployDisabled: false, at);
        var newer = OpenRequest(xml, deployDisabled: false, at.AddMinutes(1));
        var disabledFlag = OpenRequest(xml, deployDisabled: true, at.AddMinutes(-5));
        var otherXml = OpenRequest("<definitions id='open-b'/>", deployDisabled: false, at.AddMinutes(-5));
        var withdrawn = OpenRequest(xml, deployDisabled: false, at.AddMinutes(-10));
        withdrawn.Withdraw("ci-bot", at.AddMinutes(-9));
        // Approved with a failed deploy: a resubmit tries the deploy again rather than finding it.
        var approvedFailed = new DeploymentRequestState();
        approvedFailed.Submit(Guid.NewGuid(), "open-process", xml, "ci-bot", null, 0, false, at.AddMinutes(-20));
        approvedFailed.MarkDeployFailed("start event registration failed");
        await using (var db = await commandFactory.CreateDbContextAsync())
        {
            db.DeploymentRequests.AddRange(oldest, newer, disabledFlag, otherXml, withdrawn, approvedFailed);
            await db.SaveChangesAsync();
        }

        // Act
        var found = await service.FindOpenDeploymentRequest(xml, deployDisabled: false);
        var none = await service.FindOpenDeploymentRequest("<definitions id='open-c'/>", deployDisabled: false);

        // Assert
        Assert.IsNotNull(found);
        Assert.AreEqual(oldest.Id, found.Id, "withdrawn and approved ones don't count; the other flag and XML don't match");
        Assert.IsNull(none);
    }

    private static DeploymentRequestState OpenRequest(string xml, bool deployDisabled, DateTimeOffset at)
    {
        var request = new DeploymentRequestState();
        request.Submit(Guid.NewGuid(), "open-process", xml, "ci-bot", null, 1, deployDisabled, at);
        return request;
    }

    // ─────────────────────────────────────────────────
    // GetVersionFingerprints — the environments board compares environments by BPMN hash (#900)
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetVersionFingerprints_LatestOnly_ReturnsEachKeysLatestVersionAndItsHash(PersistenceProvider provider)
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);
        using var db = commandFactory.CreateDbContext();
        await SeedProcessDefinition(db, "fp-a:1", "fp-a", 1, bpmnXml: "<same/>");
        await SeedProcessDefinition(db, "fp-a:2", "fp-a", 2, bpmnXml: "<changed/>");
        await SeedProcessDefinition(db, "fp-b:1", "fp-b", 1, bpmnXml: "<same/>");

        // Act
        var latest = await service.GetVersionFingerprints(["fp-a", "fp-b", "fp-missing"], latestOnly: true, ProcessScope.All);
        var all = await service.GetVersionFingerprints(["fp-a"], latestOnly: false, ProcessScope.All);

        // Assert
        CollectionAssert.AreEqual(new[] { ("fp-a", 2), ("fp-b", 1) },
            latest.Select(f => (f.ProcessDefinitionKey, f.Version)).ToArray());
        CollectionAssert.AreEqual(new[] { 2, 1 }, all.Select(f => f.Version).ToArray());
        Assert.AreEqual(all[1].BpmnSha256, latest[1].BpmnSha256, "Same BPMN, same hash, across keys");
        Assert.AreNotEqual(all[0].BpmnSha256, all[1].BpmnSha256);
    }

    // ─────────────────────────────────────────────────
    // ProcessDefinitions list columns (#1224) — counts and hash stored at save, (key, version) unique
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task RepositorySave_WritesCountsAndHash(PersistenceProvider provider)
    {
        // Arrange — the deploy path's writer
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (_, commandFactory) = BuildService(fixture, provider);
        var repository = new EfCoreProcessDefinitionRepository(fixture.CommandFactory, fixture.QueryContextFactory);

        // Act — start, gateway, end and two flows
        await repository.SaveAsync(CreateProcessDefinition("cols:1:ts", "cols", 1, bpmnXml: "<cols/>", createConditionalFlow: true));

        // Assert
        await using var read = commandFactory.CreateDbContext();
        var row = await read.ProcessDefinitions
            .Where(d => d.ProcessDefinitionId == "cols:1:ts")
            .Select(d => new
            {
                Activities = EF.Property<int>(d, FleanModelConfiguration.ActivityCount),
                Flows = EF.Property<int>(d, FleanModelConfiguration.SequenceFlowCount),
                Hash = EF.Property<string>(d, FleanModelConfiguration.BpmnSha256)
            })
            .SingleAsync();
        Assert.AreEqual(3, row.Activities);
        Assert.AreEqual(2, row.Flows);
        Assert.AreEqual(ProcessDefinitionListColumns.Sha256("<cols/>"), row.Hash);
        Assert.AreEqual(64, row.Hash.Length);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task ProcessDefinitionLists_ReadStoredColumns_NotTheXmlOrWorkflow(PersistenceProvider provider)
    {
        // Arrange — a stored definition whose XML and workflow columns are then overwritten with
        // values that cannot be deserialized: a list that read them would fail or change.
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);
        using var db = commandFactory.CreateDbContext();
        await SeedProcessDefinition(db, "lean:1:ts", "lean", 1, bpmnXml: "<lean/>", createConditionalFlow: true);
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE \"ProcessDefinitions\" SET \"Workflow\" = 'not json', \"BpmnXml\" = '<other/>'");

        // Act
        var all = await service.GetAllProcessDefinitions(new PageRequest(PageSize: 10), ProcessScope.All);
        var groups = await service.GetProcessDefinitionGroups(new PageRequest(PageSize: 10), ProcessScope.All);
        var fingerprints = await service.GetVersionFingerprints(["lean"], latestOnly: true, ProcessScope.All);

        // Assert
        var summary = all.Items.Single();
        Assert.AreEqual(3, summary.ActivitiesCount);
        Assert.AreEqual(2, summary.SequenceFlowsCount);
        var grouped = groups.Items.Single().Versions.Single();
        Assert.AreEqual(3, grouped.ActivitiesCount);
        Assert.AreEqual(2, grouped.SequenceFlowsCount);
        Assert.AreEqual(ProcessDefinitionListColumns.Sha256("<lean/>"), fingerprints.Single().BpmnSha256,
            "The hash stored at save, not one computed from the column");
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task ProcessDefinitionSave_SameKeyAndVersion_IsRejected(PersistenceProvider provider)
    {
        // Arrange — the ids differ (they carry the deploy time), the key and version do not
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (_, commandFactory) = BuildService(fixture, provider);
        using (var db = commandFactory.CreateDbContext())
            await SeedProcessDefinition(db, "dup:1:first", "dup", 1);

        // Act + Assert
        using var second = commandFactory.CreateDbContext();
        await Assert.ThrowsAsync<DbUpdateException>(
            () => SeedProcessDefinition(second, "dup:1:second", "dup", 1));

        await using var read = commandFactory.CreateDbContext();
        Assert.AreEqual(1, await read.ProcessDefinitions.CountAsync(d => d.ProcessDefinitionKey == "dup"));
    }

    private static InstanceStateSnapshot GrainSnapshot(bool started) =>
        new(started ? ["task1"] : [], [], started, false, false, false,
            [], [], [], [], null, started ? DateTimeOffset.UtcNow : null, null, null, null,
            StateVersion: 3, IsFromReadModel: false);

    private static IGrainFactory GrainFactoryAnswering(Guid instanceId, InstanceStateSnapshot snapshot)
    {
        var grain = Substitute.For<IWorkflowInstanceGrain>();
        grain.GetStateSnapshot().Returns(ValueTask.FromResult(snapshot));
        var grainFactory = Substitute.For<IGrainFactory>();
        grainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId, null).Returns(grain);
        return grainFactory;
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetStateSnapshot_ReturnsSnapshot_WithActiveAndCompletedActivities(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        var processDefId = "proc:1:ts";
        await SeedProcessDefinition(db, processDefId, "proc", 1);
        await SeedWorkflowInstance(db, instanceId, processDefinitionId: processDefId, isStarted: true, isCompleted: true);

        var activeAiId = Guid.NewGuid();
        var completedAiId = Guid.NewGuid();

        // Active entry — set enriched fields directly on the entry
        var activeEntry = new ActivityInstanceEntry(activeAiId, "task1", instanceId);
        activeEntry.SetActivityType("TaskActivity");
        activeEntry.Execute(DateTimeOffset.UtcNow); // sets IsExecuting = true
        db.WorkflowActivityInstanceEntries.Add(activeEntry);
        await db.SaveChangesAsync();

        // Completed entry — set enriched fields directly on the entry
        var completedEntry = new ActivityInstanceEntry(completedAiId, "start", instanceId);
        completedEntry.SetActivityType("StartEvent");
        completedEntry.Execute(DateTimeOffset.UtcNow);
        completedEntry.Complete(DateTimeOffset.UtcNow); // sets IsCompleted = true
        db.WorkflowActivityInstanceEntries.Add(completedEntry);
        await db.SaveChangesAsync();

        var result = await service.GetStateSnapshot(instanceId, ProcessScope.All);

        Assert.IsNotNull(result);
        Assert.AreEqual(1, result.ActiveActivityIds.Count);
        Assert.AreEqual("task1", result.ActiveActivityIds[0]);
        Assert.AreEqual(1, result.CompletedActivityIds.Count);
        Assert.AreEqual("start", result.CompletedActivityIds[0]);
        Assert.AreEqual(1, result.ActiveActivities.Count);
        Assert.AreEqual("task1", result.ActiveActivities[0].ActivityId);
        Assert.IsTrue(result.ActiveActivities[0].IsExecuting);
        Assert.AreEqual(1, result.CompletedActivities.Count);
        Assert.AreEqual("start", result.CompletedActivities[0].ActivityId);
        Assert.IsTrue(result.CompletedActivities[0].IsCompleted);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetStateSnapshot_ReturnsSnapshot_WithVariables(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true, isCompleted: true);

        var varsId = Guid.NewGuid();
        var vars = new WorkflowVariablesState(varsId, instanceId);
        db.WorkflowVariableStates.Add(vars);
        await db.SaveChangesAsync();

        // Set variables via EF property override since Merge is internal
        dynamic expando = new ExpandoObject();
        ((IDictionary<string, object>)expando)["key1"] = "value1";
        ((IDictionary<string, object>)expando)["key2"] = "42";
        db.Entry(vars).Property(e => e.Variables).CurrentValue = (ExpandoObject)expando;
        await db.SaveChangesAsync();

        var result = await service.GetStateSnapshot(instanceId, ProcessScope.All);

        Assert.IsNotNull(result);
        Assert.AreEqual(1, result.VariableStates.Count);
        Assert.AreEqual(varsId, result.VariableStates[0].VariablesId);
        Assert.AreEqual("value1", result.VariableStates[0].Variables["key1"]);
        Assert.AreEqual("42", result.VariableStates[0].Variables["key2"]);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetStateSnapshot_ReturnsSnapshot_WithConditionSequences(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        var processDefId = "proc:1:ts";
        await SeedProcessDefinition(db, processDefId, "proc", 1, bpmnXml: "<bpmn/>",
            createConditionalFlow: true);
        await SeedWorkflowInstance(db, instanceId, processDefinitionId: processDefId, isStarted: true, isCompleted: true);

        var gatewayAiId = Guid.NewGuid();
        var cs = new ConditionSequenceState("condFlow1", gatewayAiId, instanceId);
        db.WorkflowConditionSequenceStates.Add(cs);
        db.Entry(cs).Property(e => e.Result).CurrentValue = true;
        db.Entry(cs).Property(e => e.IsEvaluated).CurrentValue = true;
        await db.SaveChangesAsync();

        var result = await service.GetStateSnapshot(instanceId, ProcessScope.All);

        Assert.IsNotNull(result);
        Assert.AreEqual(1, result.ConditionSequences.Count);
        Assert.AreEqual("condFlow1", result.ConditionSequences[0].SequenceFlowId);
        Assert.IsTrue(result.ConditionSequences[0].Result);
        // Condition enrichment from the workflow definition
        Assert.AreEqual("x > 10", result.ConditionSequences[0].Condition);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetStateSnapshot_ReturnsSnapshot_WithProcessDefinitionId(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        var processDefId = "myproc:1:ts";
        await SeedProcessDefinition(db, processDefId, "myproc", 1);
        await SeedWorkflowInstance(db, instanceId, processDefinitionId: processDefId, isStarted: true, isCompleted: true);

        var result = await service.GetStateSnapshot(instanceId, ProcessScope.All);

        Assert.IsNotNull(result);
        Assert.AreEqual("myproc:1:ts", result.ProcessDefinitionId);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetStateSnapshot_ReturnsSnapshot_WithTimestamps(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        var createdAt = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var executionStartedAt = new DateTimeOffset(2026, 1, 1, 10, 0, 1, TimeSpan.Zero);
        var completedAt = new DateTimeOffset(2026, 1, 1, 10, 0, 5, TimeSpan.Zero);

        await SeedWorkflowInstance(db, instanceId,
            isStarted: true, isCompleted: true,
            createdAt: createdAt, executionStartedAt: executionStartedAt, completedAt: completedAt);

        var result = await service.GetStateSnapshot(instanceId, ProcessScope.All);

        Assert.IsNotNull(result);
        Assert.IsTrue(result.IsStarted);
        Assert.IsTrue(result.IsCompleted);
        Assert.AreEqual(createdAt, result.CreatedAt);
        Assert.AreEqual(executionStartedAt, result.ExecutionStartedAt);
        Assert.AreEqual(completedAt, result.CompletedAt);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetStateSnapshot_ReturnsErrorState_OnFailedActivity(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true, isCompleted: true);

        var aiId = Guid.NewGuid();
        var entry = new ActivityInstanceEntry(aiId, "task1", instanceId);
        entry.SetActivityType("ScriptTask");
        entry.Execute(DateTimeOffset.UtcNow);
        entry.Fail("500", "Something went wrong", DateTimeOffset.UtcNow);
        db.WorkflowActivityInstanceEntries.Add(entry);
        await db.SaveChangesAsync();

        var result = await service.GetStateSnapshot(instanceId, ProcessScope.All);

        Assert.IsNotNull(result);
        Assert.AreEqual(1, result.CompletedActivities.Count);
        var snapshot = result.CompletedActivities[0];
        Assert.IsNotNull(snapshot.ErrorState);
        Assert.AreEqual("500", snapshot.ErrorState.Code);
        Assert.AreEqual("Something went wrong", snapshot.ErrorState.Message);
    }

    // ─────────────────────────────────────────────────
    // GetAllProcessDefinitions
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetAllProcessDefinitions_Paged_ReturnsAll_OrderedByKeyThenVersion(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "beta:2:ts", "beta", 2);
        await SeedProcessDefinition(db, "alpha:1:ts", "alpha", 1);
        await SeedProcessDefinition(db, "beta:1:ts", "beta", 1);
        await SeedProcessDefinition(db, "alpha:2:ts", "alpha", 2);

        var paged = await service.GetAllProcessDefinitions(
            new PageRequest(PageSize: int.MaxValue, Sorts: "processDefinitionKey,version"), ProcessScope.All);

        Assert.AreEqual(4, paged.TotalCount);
        Assert.AreEqual(4, paged.Items.Count);
        Assert.AreEqual("alpha", paged.Items[0].ProcessDefinitionKey);
        Assert.AreEqual(1, paged.Items[0].Version);
        Assert.AreEqual("alpha", paged.Items[1].ProcessDefinitionKey);
        Assert.AreEqual(2, paged.Items[1].Version);
        Assert.AreEqual("beta", paged.Items[2].ProcessDefinitionKey);
        Assert.AreEqual(1, paged.Items[2].Version);
        Assert.AreEqual("beta", paged.Items[3].ProcessDefinitionKey);
        Assert.AreEqual(2, paged.Items[3].Version);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetAllProcessDefinitions_Paged_ReturnsEmpty_WhenNoneExist(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        var paged = await service.GetAllProcessDefinitions(new PageRequest(PageSize: int.MaxValue), ProcessScope.All);

        Assert.AreEqual(0, paged.TotalCount);
        Assert.AreEqual(0, paged.Items.Count);
    }

    // ─────────────────────────────────────────────────
    // GetMaxVersionByKeyAsync
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetMaxVersionByKeyAsync_ReturnsHighestVersionOfThatKey_OrZero(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();
        await SeedProcessDefinition(db, "x:1:ts", "x", 1);
        await SeedProcessDefinition(db, "x:2:ts", "x", 2);
        await SeedProcessDefinition(db, "x:3:ts", "x", 3);
        await SeedProcessDefinition(db, "y:1:ts", "y", 1);

        Assert.AreEqual(3, await service.GetMaxVersionByKeyAsync("x", ProcessScope.All), "highest of several deployments");
        Assert.AreEqual(1, await service.GetMaxVersionByKeyAsync("y", ProcessScope.All), "single deployment");
        Assert.AreEqual(0, await service.GetMaxVersionByKeyAsync("z", ProcessScope.All), "unknown key");
    }

    // ─────────────────────────────────────────────────
    // GetInstancesByKey
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetInstancesByKey_ReturnsMatchingInstances(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "mykey:1:ts", "mykey", 1);
        await SeedProcessDefinition(db, "mykey:2:ts", "mykey", 2);
        await SeedProcessDefinition(db, "other:1:ts", "other", 1);

        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        await SeedWorkflowInstance(db, id1, processDefinitionId: "mykey:1:ts", isStarted: true);
        await SeedWorkflowInstance(db, id2, processDefinitionId: "mykey:2:ts", isStarted: true, isCompleted: true);
        await SeedWorkflowInstance(db, id3, processDefinitionId: "other:1:ts", isStarted: true);

        var results = await service.GetInstancesByKey("mykey", new PageRequest(PageSize: 100), ProcessScope.All);

        Assert.AreEqual(2, results.Items.Count);
        var instanceIds = results.Items.Select(r => r.InstanceId).ToList();
        CollectionAssert.Contains(instanceIds, id1);
        CollectionAssert.Contains(instanceIds, id2);
        CollectionAssert.DoesNotContain(instanceIds, id3);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetInstancesByKey_ReturnsEmpty_WhenNoMatch(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "existing:1:ts", "existing", 1);
        await SeedWorkflowInstance(db, Guid.NewGuid(), processDefinitionId: "existing:1:ts", isStarted: true);

        var results = await service.GetInstancesByKey("nonexistent", new PageRequest(), ProcessScope.All);

        Assert.AreEqual(0, results.Items.Count);
        Assert.AreEqual(0, results.TotalCount);
    }

    // ─────────────────────────────────────────────────
    // GetInstancesByKeyAndVersion
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetInstancesByKeyAndVersion_ReturnsMatchingInstances(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "key:1:ts", "key", 1);
        await SeedProcessDefinition(db, "key:2:ts", "key", 2);

        var v1Instance = Guid.NewGuid();
        var v2Instance = Guid.NewGuid();
        await SeedWorkflowInstance(db, v1Instance, processDefinitionId: "key:1:ts", isStarted: true);
        await SeedWorkflowInstance(db, v2Instance, processDefinitionId: "key:2:ts", isStarted: true);

        var results = await service.GetInstancesByKeyAndVersion("key", 1, new PageRequest(), ProcessScope.All);

        Assert.AreEqual(1, results.Items.Count);
        Assert.AreEqual(v1Instance, results.Items[0].InstanceId);
        Assert.AreEqual("key:1:ts", results.Items[0].ProcessDefinitionId);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetInstancesByKeyAndVersion_ReturnsEmpty_WhenVersionNotFound(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "key:1:ts", "key", 1);
        await SeedWorkflowInstance(db, Guid.NewGuid(), processDefinitionId: "key:1:ts", isStarted: true);

        var results = await service.GetInstancesByKeyAndVersion("key", 99, new PageRequest(), ProcessScope.All);

        Assert.AreEqual(0, results.Items.Count);
        Assert.AreEqual(0, results.TotalCount);
    }

    // ─────────────────────────────────────────────────
    // GetInstancesByKey (paginated)
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetInstancesByKey_Paginated_ReturnsPagedResult(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "paged:1:ts", "paged", 1);
        for (int i = 0; i < 5; i++)
            await SeedWorkflowInstance(db, Guid.NewGuid(), processDefinitionId: "paged:1:ts", isStarted: true);

        var page1 = await service.GetInstancesByKey("paged", new PageRequest(Page: 1, PageSize: 2), ProcessScope.All);
        var page2 = await service.GetInstancesByKey("paged", new PageRequest(Page: 2, PageSize: 2), ProcessScope.All);
        var page3 = await service.GetInstancesByKey("paged", new PageRequest(Page: 3, PageSize: 2), ProcessScope.All);

        Assert.AreEqual(2, page1.Items.Count);
        Assert.AreEqual(5, page1.TotalCount);
        Assert.AreEqual(1, page1.Page);
        Assert.AreEqual(2, page1.PageSize);

        Assert.AreEqual(2, page2.Items.Count);
        Assert.AreEqual(5, page2.TotalCount);
        Assert.AreEqual(2, page2.Page);

        Assert.AreEqual(1, page3.Items.Count, "last page holds the remainder");
        Assert.AreEqual(5, page3.TotalCount);
        Assert.IsFalse(page1.IsTotalCountCapped, "a count under the cap is exact");
    }

    /// <summary>
    /// #1223: a list no longer counts every matching instance. Past the cap it stops at cap + 1
    /// and says so; a page beyond the cap still counts up to its own end, so a next page is known.
    /// </summary>
    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetInstancesByKey_CapsTheCount_WhenMoreInstancesThanTheCapMatch(PersistenceProvider provider)
    {
        // Arrange — cap + 5 instances of one process
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);
        using var db = commandFactory.CreateDbContext();
        const int cap = WorkflowQueryService.InstanceCountCap;
        await SeedProcessDefinition(db, "busy:1:ts", "busy", 1);
        await SeedWorkflowInstances(db, "busy:1:ts", cap + 5);

        // Act
        var first = await service.GetInstancesByKey("busy", new PageRequest(Page: 1, PageSize: 100), ProcessScope.All);
        var lastFull = await service.GetInstancesByKey("busy", new PageRequest(Page: cap / 100, PageSize: 100), ProcessScope.All);
        var beyondCap = await service.GetInstancesByKey("busy", new PageRequest(Page: cap / 100 + 1, PageSize: 100), ProcessScope.All);
        var byVersion = await service.GetInstancesByKeyAndVersion("busy", 1, new PageRequest(Page: 1, PageSize: 100), ProcessScope.All);

        // Assert
        Assert.HasCount(100, first.Items);
        Assert.IsTrue(first.IsTotalCountCapped);
        Assert.AreEqual(cap + 1, first.TotalCount, "counting stops one past the cap");
        Assert.IsTrue(lastFull.IsTotalCountCapped, "the page ending at the cap still has a next page");
        Assert.AreEqual(cap + 1, lastFull.TotalCount);
        Assert.HasCount(5, beyondCap.Items);
        Assert.IsFalse(beyondCap.IsTotalCountCapped, "the page past the cap counts to its own end");
        Assert.AreEqual(cap + 5, beyondCap.TotalCount);
        Assert.IsTrue(byVersion.IsTotalCountCapped);
        Assert.AreEqual(cap + 1, byVersion.TotalCount);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetInstancesByKey_Paginated_SortsByCreatedAtDescending(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "sorted:1:ts", "sorted", 1);
        var oldest = Guid.NewGuid();
        var newest = Guid.NewGuid();
        await SeedWorkflowInstance(db, oldest, processDefinitionId: "sorted:1:ts", isStarted: true,
            createdAt: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await SeedWorkflowInstance(db, newest, processDefinitionId: "sorted:1:ts", isStarted: true,
            createdAt: new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));

        var result = await service.GetInstancesByKey("sorted",
            new PageRequest(Sorts: "-CreatedAt"), ProcessScope.All);

        Assert.AreEqual(2, result.Items.Count);
        Assert.AreEqual(newest, result.Items[0].InstanceId);
        Assert.AreEqual(oldest, result.Items[1].InstanceId);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetInstancesByKey_Paginated_FiltersCompleted(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "filtered:1:ts", "filtered", 1);
        await SeedWorkflowInstance(db, Guid.NewGuid(), processDefinitionId: "filtered:1:ts",
            isStarted: true, isCompleted: true);
        await SeedWorkflowInstance(db, Guid.NewGuid(), processDefinitionId: "filtered:1:ts",
            isStarted: true, isCompleted: false);
        await SeedWorkflowInstance(db, Guid.NewGuid(), processDefinitionId: "filtered:1:ts",
            isStarted: true, isCompleted: false);

        var result = await service.GetInstancesByKey("filtered",
            new PageRequest(Filters: "IsCompleted==true"), ProcessScope.All);

        Assert.AreEqual(1, result.Items.Count);
        Assert.AreEqual(1, result.TotalCount);
        Assert.IsTrue(result.Items[0].IsCompleted);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetInstancesByKey_Paginated_NormalizesInvalidPage(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "norm:1:ts", "norm", 1);
        await SeedWorkflowInstance(db, Guid.NewGuid(), processDefinitionId: "norm:1:ts", isStarted: true);

        var result = await service.GetInstancesByKey("norm",
            new PageRequest(Page: -1, PageSize: 0), ProcessScope.All);

        Assert.AreEqual(1, result.Page);
        Assert.AreEqual(1, result.PageSize);
    }

    // ─────────────────────────────────────────────────
    // GetInstancesByKeyAndVersion (paginated)
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetInstancesByKeyAndVersion_Paginated_ReturnsPagedResult(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "pvkey:1:ts", "pvkey", 1);
        await SeedProcessDefinition(db, "pvkey:2:ts", "pvkey", 2);

        for (int i = 0; i < 3; i++)
            await SeedWorkflowInstance(db, Guid.NewGuid(), processDefinitionId: "pvkey:1:ts", isStarted: true);
        await SeedWorkflowInstance(db, Guid.NewGuid(), processDefinitionId: "pvkey:2:ts", isStarted: true);

        var result = await service.GetInstancesByKeyAndVersion("pvkey", 1,
            new PageRequest(Page: 1, PageSize: 2), ProcessScope.All);

        Assert.AreEqual(2, result.Items.Count);
        Assert.AreEqual(3, result.TotalCount);
    }

    // ─────────────────────────────────────────────────
    // GetBpmnXml
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetBpmnXml_ReturnsBpmn_WhenInstanceExists(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var bpmn = "<bpmn:definitions>full xml here</bpmn:definitions>";
        await SeedProcessDefinition(db, "proc:1:ts", "proc", 1, bpmnXml: bpmn);

        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, processDefinitionId: "proc:1:ts", isStarted: true);

        var result = await service.GetBpmnXml(instanceId, ProcessScope.All);

        Assert.AreEqual(bpmn, result);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetBpmnXml_ReturnsNull_WhenInstanceNotFound(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        var result = await service.GetBpmnXml(Guid.NewGuid(), ProcessScope.All);

        Assert.IsNull(result);
    }

    // ─────────────────────────────────────────────────
    // GetBpmnXmlByKey
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetBpmnXmlByKey_ReturnsLatestVersion(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "proc:1:ts", "proc", 1, bpmnXml: "<bpmn>v1</bpmn>");
        await SeedProcessDefinition(db, "proc:2:ts", "proc", 2, bpmnXml: "<bpmn>v2</bpmn>");
        await SeedProcessDefinition(db, "proc:3:ts", "proc", 3, bpmnXml: "<bpmn>v3</bpmn>");

        var result = await service.GetBpmnXmlByKey("proc", ProcessScope.All);

        Assert.AreEqual("<bpmn>v3</bpmn>", result);
    }

    // ─────────────────────────────────────────────────
    // GetBpmnXmlByKeyAndVersion
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetBpmnXmlByKeyAndVersion_ReturnsExactVersion(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "proc:1:ts", "proc", 1, bpmnXml: "<bpmn>v1</bpmn>");
        await SeedProcessDefinition(db, "proc:2:ts", "proc", 2, bpmnXml: "<bpmn>v2</bpmn>");

        var result = await service.GetBpmnXmlByKeyAndVersion("proc", 1, ProcessScope.All);

        Assert.AreEqual("<bpmn>v1</bpmn>", result);
    }

    // ─────────────────────────────────────────────────
    // GetAllProcessDefinitions (paginated)
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetAllProcessDefinitions_Paginated_ReturnsPagedResult(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        for (int i = 1; i <= 5; i++)
            await SeedProcessDefinition(db, $"pagdef:key{i}:1:ts", $"key{i}", 1);

        var result = await service.GetAllProcessDefinitions(new PageRequest(Page: 1, PageSize: 2), ProcessScope.All);
        var page2 = await service.GetAllProcessDefinitions(new PageRequest(Page: 2, PageSize: 2), ProcessScope.All);

        Assert.AreEqual(2, result.Items.Count);
        Assert.AreEqual(5, result.TotalCount);
        Assert.AreEqual(1, result.Page);
        Assert.AreEqual(2, result.PageSize);

        Assert.AreEqual(2, page2.Items.Count);
        Assert.AreEqual(5, page2.TotalCount);
        Assert.AreEqual(2, page2.Page);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetAllProcessDefinitions_Paginated_FiltersByIsActive(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "active:1:ts", "activeproc", 1);
        await SeedProcessDefinition(db, "inactive:1:ts", "inactiveproc", 1);
        // Disable the second definition
        var def = await db.ProcessDefinitions.FindAsync("inactive:1:ts");
        def!.Disable();
        await db.SaveChangesAsync();

        var result = await service.GetAllProcessDefinitions(
            new PageRequest(Filters: "IsActive==true"), ProcessScope.All);

        Assert.AreEqual(1, result.Items.Count);
        Assert.AreEqual("activeproc", result.Items[0].ProcessDefinitionKey);
    }

    // ─────────────────────────────────────────────────
    // GetProcessDefinitionGroups
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetProcessDefinitionGroups_ReturnsCorrectPage(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        for (int i = 1; i <= 5; i++)
        {
            await SeedProcessDefinition(db, $"grp:key{i}:1:ts", $"grpkey{i}", 1);
            await SeedProcessDefinition(db, $"grp:key{i}:2:ts", $"grpkey{i}", 2);
        }

        var result = await service.GetProcessDefinitionGroups(
            new PageRequest(Page: 1, PageSize: 2), ProcessScope.All);
        var lastPage = await service.GetProcessDefinitionGroups(
            new PageRequest(Page: 3, PageSize: 2), ProcessScope.All);

        Assert.AreEqual(2, result.Items.Count);
        Assert.AreEqual(5, result.TotalCount);
        Assert.AreEqual(1, result.Page);
        Assert.AreEqual(2, result.PageSize);

        Assert.AreEqual(1, lastPage.Items.Count, "last page holds the remainder");
        Assert.AreEqual(5, lastPage.TotalCount);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetProcessDefinitionGroups_SearchByKey_FiltersCorrectly(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "grpsrch:order:1:ts", "order-process", 1);
        await SeedProcessDefinition(db, "grpsrch:payment:1:ts", "payment-process", 1);
        await SeedProcessDefinition(db, "grpsrch:user:1:ts", "user-signup", 1);

        var result = await service.GetProcessDefinitionGroups(
            new PageRequest(Filters: "ProcessDefinitionKey@=order"), ProcessScope.All);

        Assert.AreEqual(1, result.Items.Count);
        Assert.AreEqual("order-process", result.Items[0].ProcessDefinitionKey);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetProcessDefinitionGroups_FilterByActive_FiltersCorrectly(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "grpact:active:1:ts", "grpactiveproc", 1);
        await SeedProcessDefinition(db, "grpact:inactive:1:ts", "grpinactiveproc", 1);
        var def = await db.ProcessDefinitions.FindAsync("grpact:inactive:1:ts");
        def!.Disable();
        await db.SaveChangesAsync();

        var result = await service.GetProcessDefinitionGroups(
            new PageRequest(Filters: "IsActive==true"), ProcessScope.All);

        Assert.AreEqual(1, result.Items.Count);
        Assert.AreEqual("grpactiveproc", result.Items[0].ProcessDefinitionKey);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetProcessDefinitionGroups_SortByDeployedAt_CorrectOrder(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "grpsort:old:1:ts", "grpsortold", 1,
            deployedAt: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await SeedProcessDefinition(db, "grpsort:new:1:ts", "grpsortnew", 1,
            deployedAt: new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));

        var result = await service.GetProcessDefinitionGroups(
            new PageRequest(Sorts: "-DeployedAt"), ProcessScope.All);

        Assert.AreEqual(2, result.Items.Count);
        Assert.AreEqual("grpsortnew", result.Items[0].ProcessDefinitionKey);
        Assert.AreEqual("grpsortold", result.Items[1].ProcessDefinitionKey);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetProcessDefinitionGroups_EmptyResult_ReturnsEmptyPage(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        var result = await service.GetProcessDefinitionGroups(
            new PageRequest(Filters: "ProcessDefinitionKey@=nonexistent"), ProcessScope.All);

        Assert.AreEqual(0, result.Items.Count);
        Assert.AreEqual(0, result.TotalCount);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetProcessDefinitionGroups_GroupContainsAllVersions(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        await SeedProcessDefinition(db, "grpver:mykey:1:ts", "grpvermykey", 1);
        await SeedProcessDefinition(db, "grpver:mykey:2:ts", "grpvermykey", 2);
        await SeedProcessDefinition(db, "grpver:mykey:3:ts", "grpvermykey", 3);

        var result = await service.GetProcessDefinitionGroups(new PageRequest(), ProcessScope.All);

        Assert.AreEqual(1, result.Items.Count);
        var group = result.Items[0];
        Assert.AreEqual("grpvermykey", group.ProcessDefinitionKey);
        Assert.AreEqual(3, group.Versions.Count);
        Assert.AreEqual(3, group.Versions[0].Version);
        Assert.AreEqual(2, group.Versions[1].Version);
        Assert.AreEqual(1, group.Versions[2].Version);
    }

    // ─────────────────────────────────────────────────
    // GetPendingUserTasks (paginated)
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_ReturnsPagedResult(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);

        for (int i = 0; i < 5; i++)
            await SeedUserTask(db, Guid.NewGuid(), instanceId, $"task{i}");

        var result = await service.GetPendingUserTasks(null, null,
            new PageRequest(Page: 1, PageSize: 2), ProcessScope.All);

        Assert.AreEqual(2, result.Items.Count);
        Assert.AreEqual(5, result.TotalCount);
        Assert.AreEqual(1, result.Page);
        Assert.AreEqual(2, result.PageSize);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_FiltersByAssignee(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);

        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task1", assignee: "alice");
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task2", assignee: "bob");
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task3",
            candidateUsers: new List<string> { "alice", "charlie" });

        var result = await service.GetPendingUserTasks("alice", null, new PageRequest(), ProcessScope.All);

        // Should return task1 (direct assignment) and task3 (candidate user)
        Assert.AreEqual(2, result.Items.Count);
        Assert.AreEqual(2, result.TotalCount);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_AssigneeFilterIncludesTasksClaimedThroughAGroup(PersistenceProvider provider)
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);
        using var db = commandFactory.CreateDbContext();
        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "claimedByAlice",
            candidateGroups: new List<string> { "managers" },
            taskState: UserTaskLifecycleState.Claimed, claimedBy: "alice");
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "claimedByBob",
            candidateGroups: new List<string> { "managers" },
            taskState: UserTaskLifecycleState.Claimed, claimedBy: "bob");

        // Act
        var result = await service.GetPendingUserTasks("alice", null, new PageRequest(), ProcessScope.All);

        // Assert
        Assert.AreEqual(1, result.TotalCount);
        Assert.AreEqual("claimedByAlice", result.Items.Single().ActivityId);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_FiltersByCandidateGroup(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);

        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task1",
            candidateGroups: new List<string> { "managers" });
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task2",
            candidateGroups: new List<string> { "engineers" });

        var result = await service.GetPendingUserTasks(null, "managers", new PageRequest(), ProcessScope.All);

        Assert.AreEqual(1, result.Items.Count);
        Assert.AreEqual(1, result.TotalCount);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_ExcludesCompleted(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);

        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task1",
            taskState: UserTaskLifecycleState.Created);
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task2",
            taskState: UserTaskLifecycleState.Completed);

        // Default Sieve filter is not set, but the existing behavior filters by
        // TaskState != Completed via Sieve filter
        var result = await service.GetPendingUserTasks(null, null,
            new PageRequest(Filters: "TaskState!=Completed"), ProcessScope.All);

        Assert.AreEqual(1, result.Items.Count);
        Assert.AreEqual(1, result.TotalCount);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_ExcludesCompleted_WithoutCallerFilter(PersistenceProvider provider)
    {
        // Regression (#765): GET /UserTasks returned terminal (completed / failed / cancelled)
        // tasks unless the caller passed an explicit TaskState Sieve filter.
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();

        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);

        var pendingId = Guid.NewGuid();
        await SeedUserTask(db, pendingId, instanceId, "task1",
            assignee: "alice", candidateGroups: ["managers"],
            taskState: UserTaskLifecycleState.Created);
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task2",
            assignee: "alice", candidateGroups: ["managers"],
            taskState: UserTaskLifecycleState.Completed);

        foreach (var (assignee, group) in new (string?, string?)[]
                 { (null, null), ("alice", null), (null, "managers"), ("alice", "managers") })
        {
            var result = await service.GetPendingUserTasks(assignee, group, new PageRequest(), ProcessScope.All);

            Assert.AreEqual(1, result.TotalCount, $"assignee={assignee}, group={group}");
            Assert.AreEqual(pendingId, result.Items.Single().ActivityInstanceId);
        }
    }

    // ─────────────────────────────────────────────────
    // GetPendingUserTasks (paginated) — #415 SQL pushdown
    // ─────────────────────────────────────────────────

    /// <summary>
    /// #415 / #1222. Verifies the Postgres strategy filters the text[] CandidateUsers column
    /// with array containment (<c>@&gt;</c>), the operator its partial GIN index serves.
    /// White-box test on the strategy itself — uses ToQueryString() (EF Core 5+) to inspect
    /// the generated SQL without executing it. Requires FLEANS_PG_TESTS=1 because
    /// ToQueryString needs an Npgsql provider configured on the DbContext.
    /// </summary>
    [DataTestMethod]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_FiltersByAssignee_PushesToSql_OnPostgres(PersistenceProvider provider)
    {
        Skip.IfPostgresUnavailable(provider);
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);

        var strategy = new Fleans.Persistence.PostgreSql.PostgresUserTaskFilterStrategy();
        await using var db = await fixture.QueryFactory.CreateDbContextAsync();

        // Path C: GetFilteredBase returns a FromSqlInterpolated query — verify the indexed @> filter is in the SQL.
        var query = strategy.GetFilteredBase(db, "alice", null);
        var sql = query.ToQueryString();
        Console.WriteLine($"Path C captured SQL:\n{sql}\n");

        Assert.IsTrue(sql.Contains("\"CandidateUsers\" @> ARRAY["),
            $"Expected SQL to filter CandidateUsers with array containment; got:\n{sql}");
    }

    /// <summary>
    /// #415 prototype gate (CandidateGroups mirror). Same as the assignee test but
    /// for the CandidateGroups column.
    /// </summary>
    [DataTestMethod]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_FiltersByCandidateGroup_PushesToSql_OnPostgres(PersistenceProvider provider)
    {
        Skip.IfPostgresUnavailable(provider);
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);

        var strategy = new Fleans.Persistence.PostgreSql.PostgresUserTaskFilterStrategy();
        await using var db = await fixture.QueryFactory.CreateDbContextAsync();

        var query = strategy.GetFilteredBase(db, null, "managers");
        var sql = query.ToQueryString();

        Assert.IsTrue(sql.Contains("\"CandidateGroups\" @> ARRAY["),
            $"Expected SQL to filter CandidateGroups with array containment; got:\n{sql}");
    }

    /// <summary>
    /// #1222. The AddUserTaskInboxIndexes migration creates the live-task inbox indexes, and
    /// Postgres can serve the candidate filter's array containment from the partial GIN index
    /// (the query has to keep the live-task <c>TaskState</c> predicate for that).
    /// The table is seeded and analyzed first: on an empty table the planner rightly prefers
    /// scanning one of the (empty) partial b-tree indexes, which says nothing about the GIN one.
    /// </summary>
    [DataTestMethod]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task UserTaskInboxIndexes_ExistAndServeTheCandidateFilter_OnPostgres(PersistenceProvider provider)
    {
        Skip.IfPostgresUnavailable(provider);
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();

        var indexes = await db.Database
            .SqlQueryRaw<string>("SELECT indexname AS \"Value\" FROM pg_indexes WHERE tablename = 'UserTasks'")
            .ToListAsync();
        foreach (var name in new[]
                 {
                     "IX_UserTasks_CreatedAt", "IX_UserTasks_Assignee", "IX_UserTasks_ClaimedBy",
                     "IX_UserTasks_CandidateUsers", "IX_UserTasks_CandidateGroups",
                 })
        {
            Assert.IsTrue(indexes.Contains(name), $"Missing index {name}; found: {string.Join(", ", indexes)}");
        }

        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = """
                INSERT INTO "UserTasks" ("ActivityInstanceId", "WorkflowInstanceId", "ActivityId",
                    "CandidateGroups", "CandidateUsers", "CreatedAt", "ETag", "TaskState")
                SELECT gen_random_uuid(), gen_random_uuid(), 'task',
                    ARRAY['group' || i], ARRAY['user' || i], now(), 'etag', i % 2
                FROM generate_series(1, 5000) AS i;
                ANALYZE "UserTasks";
                SET enable_seqscan = off;
                """;
            await setup.ExecuteNonQueryAsync();
        }

        foreach (var (column, index) in new[]
                 {
                     ("CandidateUsers", "IX_UserTasks_CandidateUsers"),
                     ("CandidateGroups", "IX_UserTasks_CandidateGroups"),
                 })
        {
            await using var explain = connection.CreateCommand();
            explain.CommandText =
                $"EXPLAIN SELECT * FROM \"UserTasks\" WHERE \"{column}\" @> ARRAY['alice']::text[] AND \"TaskState\" IN (0, 1)";
            var plan = new List<string>();
            await using (var reader = await explain.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                    plan.Add(reader.GetString(0));
            }

            Assert.IsTrue(plan.Any(line => line.Contains(index)),
                $"Expected the plan to use {index}; got:\n{string.Join("\n", plan)}");
        }
    }

    /// <summary>
    /// #415 escape correctness. Assignee names containing LIKE metacharacters
    /// (%, _, \) MUST be escaped so they match literally, not as wildcards.
    /// End-to-end: seeds tasks with metacharacter-laden assignees and verifies
    /// only the exact match is returned.
    /// </summary>
    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_FiltersByAssignee_HandlesLikeMetacharacters(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();
        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);

        // Three tasks, each with a candidate user containing a different LIKE metacharacter.
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task1",
            candidateUsers: new List<string> { "al%ce" });
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task2",
            candidateUsers: new List<string> { "al_ce" });
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task3",
            candidateUsers: new List<string> { "al\\ce" });

        // Search for "al%ce" — should match only task1, NOT task2 (which would match
        // if % were treated as wildcard) and NOT task3.
        var result = await service.GetPendingUserTasks("al%ce", null, new PageRequest(), ProcessScope.All);
        Assert.AreEqual(1, result.Items.Count, "Only the exact-match task should be returned");
    }

    /// <summary>
    /// #415 JSON-escape correctness. Assignee names containing double quotes —
    /// after JsonConvert.ToString, these are escaped as \". Verifies the LIKE
    /// pattern correctly matches the stored escaped form.
    /// </summary>
    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_FiltersByAssignee_HandlesJsonEscapes(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();
        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);

        // Assignee with embedded double-quote — JSON-serialized as "al\"ice".
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task1",
            candidateUsers: new List<string> { "al\"ice" });
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task2",
            candidateUsers: new List<string> { "alice" });

        var result = await service.GetPendingUserTasks("al\"ice", null, new PageRequest(), ProcessScope.All);
        Assert.AreEqual(1, result.Items.Count, "Only the quoted-name task should match");
    }

    /// <summary>
    /// #415 substring collision guard. The JSON-quote bracketing of LIKE patterns
    /// MUST distinguish "alice" from "alice2": searching for assignee "alice" against
    /// a candidate-users array of ["alice2"] should NOT match.
    /// </summary>
    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_FiltersByAssignee_AvoidsSubstringCollision(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();
        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);

        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task1",
            candidateUsers: new List<string> { "alice" });
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task2",
            candidateUsers: new List<string> { "alice2" });

        var result = await service.GetPendingUserTasks("alice", null, new PageRequest(), ProcessScope.All);
        Assert.AreEqual(1, result.Items.Count, "Substring 'alice' should not match 'alice2'");
    }

    /// <summary>
    /// #415 AND composition. Both assignee and candidateGroup filters set;
    /// only tasks matching BOTH should be returned.
    /// </summary>
    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetPendingUserTasks_Paginated_FiltersByBoth(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        using var db = commandFactory.CreateDbContext();
        var instanceId = Guid.NewGuid();
        await SeedWorkflowInstance(db, instanceId, isStarted: true);

        // task1 matches both; task2 matches assignee only; task3 matches group only.
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task1",
            assignee: "alice",
            candidateGroups: new List<string> { "managers" });
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task2",
            assignee: "alice",
            candidateGroups: new List<string> { "engineers" });
        await SeedUserTask(db, Guid.NewGuid(), instanceId, "task3",
            assignee: "bob",
            candidateGroups: new List<string> { "managers" });

        var result = await service.GetPendingUserTasks("alice", "managers", new PageRequest(), ProcessScope.All);
        Assert.AreEqual(1, result.Items.Count, "Only task matching both filters should be returned");
        Assert.AreEqual("task1", result.Items[0].ActivityId);
    }

    // ─────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────

    private static ProcessDefinition CreateProcessDefinition(
        string id, string key, int version, string bpmnXml = "<bpmn/>",
        bool createConditionalFlow = false, DateTimeOffset? deployedAt = null)
    {
        var start = new StartEvent("start");
        var end = new EndEvent("end");

        List<Activity> activities;
        List<SequenceFlow> flows;

        if (createConditionalFlow)
        {
            var gateway = new ExclusiveGateway("gw1");
            var condFlow = new ConditionalSequenceFlow("condFlow1", gateway, end, "x > 10");
            var flow1 = new SequenceFlow("flow1", start, gateway);
            activities = [start, gateway, end];
            flows = [flow1, condFlow];
        }
        else
        {
            var flow = new SequenceFlow("flow1", start, end);
            activities = [start, end];
            flows = [flow];
        }

        return new ProcessDefinition
        {
            ProcessDefinitionId = id,
            ProcessDefinitionKey = key,
            Version = version,
            DeployedAt = deployedAt ?? DateTimeOffset.UtcNow,
            BpmnXml = bpmnXml,
            Workflow = new WorkflowDefinition
            {
                WorkflowId = key,
                ProcessDefinitionId = id,
                Activities = activities,
                SequenceFlows = flows
            }
        };
    }

    // ─────────────────────────────────────────────────
    // GetRunningInstanceIds / CountRunningInstances — instance migration batches (#1069)
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetRunningInstanceIds_PagesTheRunningInstancesOfOneVersionByKeyset(PersistenceProvider provider)
    {
        // Arrange — three running instances of v1, one finished, one of v2
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);
        using var db = commandFactory.CreateDbContext();
        const string v1 = "order:1:20261101T000000.0000000Z";
        const string v2 = "order:2:20261102T000000.0000000Z";
        await SeedProcessDefinition(db, v1, "order", 1);
        await SeedProcessDefinition(db, v2, "order", 2);
        var running = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var id = Guid.NewGuid();
            running.Add(id);
            await SeedWorkflowInstance(db, id, v1);
        }
        await SeedWorkflowInstance(db, Guid.NewGuid(), v1, isCompleted: true);
        await SeedWorkflowInstance(db, Guid.NewGuid(), v2);

        // Act
        var first = await service.GetRunningInstanceIds(v1, null, 2, ProcessScope.All);
        var second = await service.GetRunningInstanceIds(v1, first[^1], 2, ProcessScope.All);
        var count = await service.CountRunningInstances(v1, ProcessScope.All);

        // Assert
        Assert.HasCount(2, first);
        Assert.HasCount(1, second);
        CollectionAssert.AreEquivalent(running, first.Concat(second).ToList(), "each running instance once, across pages");
        Assert.AreEqual(3, count);
    }

    /// <summary>
    /// #1223: on Postgres the newest-first page of one version is read from the index in order,
    /// with no sort over the version's instances, and the running-instance count and keyset
    /// migration batches use the partial index. The page plan is that of the query the service
    /// builds (<c>InstancesOf</c> + <c>NewestFirst</c>), with planner defaults, and a second version
    /// is seeded alongside. Seeded and analyzed first, so the plan does not reflect a tiny table.
    /// </summary>
    [DataTestMethod]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task InstanceListIndexes_ServeTheVersionPageAndRunningQueries_OnPostgres(PersistenceProvider provider)
    {
        Skip.IfPostgresUnavailable(provider);
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        await SeedProcessDefinition(db, "plan:1:ts", "plan", 1);
        await SeedProcessDefinition(db, "plan:2:ts", "plan", 2);

        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            // Two versions; 1 in 50 instances is still running, the rest are finished history.
            setup.CommandText = """
                INSERT INTO "WorkflowInstances" ("Id", "ProcessDefinitionId", "IsStarted", "IsCompleted",
                    "IsCancelled", "IsFailed", "CreatedAt", "ProjectedVersion")
                SELECT gen_random_uuid(), 'plan:' || (i % 2 + 1) || ':ts', true, i % 50 <> 0, false, false,
                    now() - i * interval '1 second', 0
                FROM generate_series(1, 20000) AS i;
                ANALYZE "WorkflowInstances";
                """;
            await setup.ExecuteNonQueryAsync();
        }

        // The version page exactly as the service builds it.
        await using (var page = WorkflowQueryService
                         .NewestFirst(WorkflowQueryService.InstancesOf(db.WorkflowInstances, ["plan:1:ts"]))
                         .Take(20)
                         .CreateDbCommand())
        {
            page.CommandText = "EXPLAIN " + page.CommandText;
            var plan = await ReadPlan(page);
            Assert.IsTrue(plan.Any(line => line.Contains("IX_WorkflowInstances_ProcessDefinitionId_CreatedAt_Id")),
                $"Expected the page to read the list index; got:\n{string.Join("\n", plan)}");
            Assert.IsFalse(plan.Any(line => line.Contains("Sort")),
                $"Expected no sort: the index gives the order; got:\n{string.Join("\n", plan)}");
        }

        foreach (var query in new[]
                 {
                     "SELECT count(*) FROM \"WorkflowInstances\" WHERE \"ProcessDefinitionId\" = 'plan:1:ts' AND \"IsStarted\" AND NOT \"IsCompleted\"",
                     "SELECT \"Id\" FROM \"WorkflowInstances\" WHERE \"ProcessDefinitionId\" = 'plan:1:ts' AND \"IsStarted\" AND NOT \"IsCompleted\" AND \"Id\" > '00000000-0000-0000-0000-000000000000' ORDER BY \"Id\" LIMIT 100",
                 })
        {
            await using var explain = connection.CreateCommand();
            explain.CommandText = "EXPLAIN " + query;
            var plan = await ReadPlan(explain);
            Assert.IsTrue(plan.Any(line => line.Contains("IX_WorkflowInstances_ProcessDefinitionId_Id_NotCompleted")),
                $"Expected the running-instance index; got:\n{string.Join("\n", plan)}");
        }
    }

    private static async Task<List<string>> ReadPlan(System.Data.Common.DbCommand explain)
    {
        var plan = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            plan.Add(reader.GetString(0));
        return plan;
    }

    private static async Task SeedWorkflowInstances(FleanCommandDbContext db, string processDefinitionId, int count)
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < count; i++)
        {
            var entry = db.WorkflowInstances.Add(new WorkflowInstanceState());
            entry.Property(e => e.Id).CurrentValue = Guid.NewGuid();
            entry.Property(e => e.IsStarted).CurrentValue = true;
            entry.Property(e => e.ProcessDefinitionId).CurrentValue = processDefinitionId;
            entry.Property(e => e.CreatedAt).CurrentValue = start.AddSeconds(i);
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task SeedProcessDefinition(
        FleanCommandDbContext db, string id, string key, int version,
        string bpmnXml = "<bpmn/>", bool createConditionalFlow = false,
        DateTimeOffset? deployedAt = null)
    {
        var definition = CreateProcessDefinition(id, key, version, bpmnXml, createConditionalFlow, deployedAt);
        // As EfCoreProcessDefinitionRepository.SaveAsync writes a definition (#1224).
        ProcessDefinitionListColumns.Write(db.ProcessDefinitions.Add(definition));
        await db.SaveChangesAsync();
    }

    private async Task<WorkflowInstanceState> SeedWorkflowInstance(
        FleanCommandDbContext db, Guid id, string? processDefinitionId = null,
        bool isStarted = true, bool isCompleted = false,
        DateTimeOffset? createdAt = null, DateTimeOffset? executionStartedAt = null,
        DateTimeOffset? completedAt = null, int projectedVersion = 0)
    {
        var state = new WorkflowInstanceState();
        db.WorkflowInstances.Add(state);
        var entry = db.Entry(state);
        entry.Property(e => e.Id).CurrentValue = id;
        entry.Property(e => e.IsStarted).CurrentValue = isStarted;
        entry.Property(e => e.IsCompleted).CurrentValue = isCompleted;
        entry.Property(e => e.ProcessDefinitionId).CurrentValue = processDefinitionId;
        entry.Property(e => e.CreatedAt).CurrentValue = createdAt ?? DateTimeOffset.UtcNow;
        entry.Property(e => e.ExecutionStartedAt).CurrentValue = executionStartedAt;
        entry.Property(e => e.CompletedAt).CurrentValue = completedAt;
        entry.Property<int>(FleanModelConfiguration.ProjectedVersion).CurrentValue = projectedVersion;
        await db.SaveChangesAsync();
        return state;
    }

    private static async Task SeedUserTask(
        FleanCommandDbContext db, Guid activityInstanceId, Guid workflowInstanceId,
        string activityId, string? assignee = null,
        List<string>? candidateGroups = null, List<string>? candidateUsers = null,
        UserTaskLifecycleState taskState = UserTaskLifecycleState.Created, string? claimedBy = null)
    {
        var task = new UserTaskState
        {
            ActivityInstanceId = activityInstanceId,
            WorkflowInstanceId = workflowInstanceId,
            ActivityId = activityId,
            Assignee = assignee,
            CandidateGroups = candidateGroups ?? [],
            CandidateUsers = candidateUsers ?? [],
            TaskState = taskState,
            ClaimedBy = claimedBy,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.UserTasks.Add(task);
        await db.SaveChangesAsync();
    }

    // ─────────────────────────────────────────────────
    // Registered events (#374), paged per section (#754)
    // ─────────────────────────────────────────────────

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task RegisteredEvents_EmptyDb_AllSectionsEmpty(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, _) = BuildService(fixture, provider);
        var page = new PageRequest();

        Assert.AreEqual(0, (await service.GetMessageStartEvents(page, ProcessScope.All)).TotalCount);
        Assert.AreEqual(0, (await service.GetSignalStartEvents(page, ProcessScope.All)).TotalCount);
        Assert.AreEqual(0, (await service.GetConditionalStartEvents(page, ProcessScope.All)).TotalCount);
        Assert.AreEqual(0, (await service.GetActiveMessageSubscriptions(page, ProcessScope.All)).TotalCount);
        Assert.AreEqual(0, (await service.GetActiveSignalSubscriptions(page, ProcessScope.All)).TotalCount);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task RegisteredEvents_SeedOneOfEach_SectionsMirrorSeed(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        var workflowId = Guid.NewGuid();
        var hostActivityId = Guid.NewGuid();
        await using (var db = await commandFactory.CreateDbContextAsync())
        {
            db.MessageStartEventRegistrations.Add(new MessageStartEventRegistration("order-placed", "order-process"));
            db.SignalStartEventRegistrations.Add(new SignalStartEventRegistration("system-alert", "alert-process"));
            db.ConditionalStartEventListeners.Add(new ConditionalStartEventListenerState
            {
                Key = "alert-process|cond-start",
                ProcessDefinitionKey = "alert-process",
                ActivityId = "cond-start",
                ConditionExpression = "= amount > 1000",
                IsRegistered = true
            });
            // Row key is the "name/escaped-key" composite the correlation grain writes.
            db.MessageCorrelations.Add(new MessageCorrelationState { Key = "payment-received/orders%2F123" });
            db.SignalCorrelations.Add(new SignalCorrelationState { SignalName = "cancel" });
            db.MessageSubscriptions.Add(new MessageSubscription(
                workflowId, "wait-payment", hostActivityId, "orders/123")
            { MessageName = "payment-received/orders%2F123", BusinessId = "order-123" });
            db.SignalSubscriptions.Add(new SignalSubscription(
                workflowId, "wait-cancel", hostActivityId)
            { SignalName = "cancel" });
            await db.SaveChangesAsync();
        }
        var page = new PageRequest();

        var messageStarts = await service.GetMessageStartEvents(page, ProcessScope.All);
        Assert.AreEqual(1, messageStarts.TotalCount);
        Assert.AreEqual("order-placed", messageStarts.Items[0].MessageName);
        Assert.AreEqual("order-process", messageStarts.Items[0].ProcessDefinitionKey);

        var signalStarts = await service.GetSignalStartEvents(page, ProcessScope.All);
        Assert.AreEqual(1, signalStarts.TotalCount);
        Assert.AreEqual("system-alert", signalStarts.Items[0].SignalName);

        var conditionalStarts = await service.GetConditionalStartEvents(page, ProcessScope.All);
        Assert.AreEqual(1, conditionalStarts.TotalCount);
        Assert.AreEqual("= amount > 1000", conditionalStarts.Items[0].ConditionExpression);

        var messageSubs = await service.GetActiveMessageSubscriptions(page, ProcessScope.All);
        Assert.AreEqual(1, messageSubs.TotalCount);
        var msgSub = messageSubs.Items[0];
        Assert.AreEqual("payment-received", msgSub.MessageName);
        Assert.AreEqual("orders/123", msgSub.CorrelationKey);
        Assert.AreEqual("orders%2F123", msgSub.CorrelationValue, "the escaped value a send needs (#1238)");
        Assert.AreEqual("order-123", msgSub.BusinessId);
        Assert.AreEqual(workflowId, msgSub.WorkflowInstanceId);
        Assert.AreEqual("wait-payment", msgSub.ActivityId);
        Assert.AreEqual(hostActivityId, msgSub.ActivityInstanceId);

        var signalSubs = await service.GetActiveSignalSubscriptions(page, ProcessScope.All);
        Assert.AreEqual(1, signalSubs.TotalCount);
        var sigSub = signalSubs.Items[0];
        Assert.AreEqual("cancel", sigSub.SignalName);
        Assert.AreEqual(workflowId, sigSub.WorkflowInstanceId);
        Assert.AreEqual(hostActivityId, sigSub.ActivityInstanceId);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetConditionalStartEvents_IsRegisteredFalse_ExcludedFromItemsAndCount(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        await using (var db = await commandFactory.CreateDbContextAsync())
        {
            db.ConditionalStartEventListeners.Add(new ConditionalStartEventListenerState
            {
                Key = "p|active",
                ProcessDefinitionKey = "p",
                ActivityId = "active",
                ConditionExpression = "= true",
                IsRegistered = true
            });
            db.ConditionalStartEventListeners.Add(new ConditionalStartEventListenerState
            {
                Key = "p|disabled",
                ProcessDefinitionKey = "p",
                ActivityId = "disabled",
                ConditionExpression = "= false",
                IsRegistered = false
            });
            await db.SaveChangesAsync();
        }

        var result = await service.GetConditionalStartEvents(new PageRequest(), ProcessScope.All);

        Assert.AreEqual(1, result.TotalCount);
        Assert.AreEqual(1, result.Items.Count);
        Assert.AreEqual("active", result.Items[0].ActivityId);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetActiveMessageSubscriptions_DeleteThenRoundTrip(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        // Insert → listed
        await using (var db = await commandFactory.CreateDbContextAsync())
        {
            db.MessageCorrelations.Add(new MessageCorrelationState { Key = "ephemeral/k1" });
            db.MessageSubscriptions.Add(new MessageSubscription(
                Guid.NewGuid(), "wait", Guid.NewGuid(), "k1")
            { MessageName = "ephemeral/k1" });
            await db.SaveChangesAsync();
        }
        var afterInsert = await service.GetActiveMessageSubscriptions(new PageRequest(), ProcessScope.All);
        Assert.AreEqual(1, afterInsert.TotalCount);

        // Delete → gone (proves delete-on-completion semantic surfaces with no row-level filter)
        await using (var db = await commandFactory.CreateDbContextAsync())
        {
            var row = await db.MessageSubscriptions.FirstAsync(s => s.MessageName == "ephemeral/k1");
            db.MessageSubscriptions.Remove(row);
            await db.SaveChangesAsync();
        }
        var afterDelete = await service.GetActiveMessageSubscriptions(new PageRequest(), ProcessScope.All);
        Assert.AreEqual(0, afterDelete.TotalCount);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetActiveSignalSubscriptions_DeleteThenRoundTrip(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        var wfId = Guid.NewGuid();
        await using (var db = await commandFactory.CreateDbContextAsync())
        {
            db.SignalCorrelations.Add(new SignalCorrelationState { SignalName = "ephemeral-signal" });
            db.SignalSubscriptions.Add(new SignalSubscription(
                wfId, "wait", Guid.NewGuid())
            { SignalName = "ephemeral-signal" });
            await db.SaveChangesAsync();
        }
        var afterInsert = await service.GetActiveSignalSubscriptions(new PageRequest(), ProcessScope.All);
        Assert.AreEqual(1, afterInsert.TotalCount);

        await using (var db = await commandFactory.CreateDbContextAsync())
        {
            var row = await db.SignalSubscriptions.FirstAsync(s => s.SignalName == "ephemeral-signal");
            db.SignalSubscriptions.Remove(row);
            await db.SaveChangesAsync();
        }
        var afterDelete = await service.GetActiveSignalSubscriptions(new PageRequest(), ProcessScope.All);
        Assert.AreEqual(0, afterDelete.TotalCount);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetActiveMessageSubscriptions_ReturnsOnlyRequestedPage(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        await using (var db = await commandFactory.CreateDbContextAsync())
        {
            for (var i = 0; i < 25; i++)
            {
                var key = $"msg-{i:D2}/k";
                db.MessageCorrelations.Add(new MessageCorrelationState { Key = key });
                db.MessageSubscriptions.Add(new MessageSubscription(
                    Guid.NewGuid(), "wait", Guid.NewGuid(), "k")
                { MessageName = key });
            }
            await db.SaveChangesAsync();
        }

        var first = await service.GetActiveMessageSubscriptions(new PageRequest(Page: 1, PageSize: 10), ProcessScope.All);
        var last = await service.GetActiveMessageSubscriptions(new PageRequest(Page: 3, PageSize: 10), ProcessScope.All);

        Assert.AreEqual(25, first.TotalCount);
        CollectionAssert.AreEqual(
            Enumerable.Range(0, 10).Select(i => $"msg-{i:D2}").ToList(),
            first.Items.Select(r => r.MessageName).ToList());
        Assert.AreEqual(25, last.TotalCount);
        CollectionAssert.AreEqual(
            Enumerable.Range(20, 5).Select(i => $"msg-{i:D2}").ToList(),
            last.Items.Select(r => r.MessageName).ToList());
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task GetActiveSignalSubscriptions_ReturnsOnlyRequestedPage(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        await using (var db = await commandFactory.CreateDbContextAsync())
        {
            db.SignalCorrelations.Add(new SignalCorrelationState { SignalName = "fanout" });
            for (var i = 0; i < 25; i++)
                db.SignalSubscriptions.Add(new SignalSubscription(
                    Guid.NewGuid(), $"wait-{i:D2}", Guid.NewGuid())
                { SignalName = "fanout" });
            await db.SaveChangesAsync();
        }

        var pages = new List<SignalSubscriptionRow>();
        for (var p = 1; p <= 3; p++)
        {
            var result = await service.GetActiveSignalSubscriptions(new PageRequest(Page: p, PageSize: 10), ProcessScope.All);
            Assert.AreEqual(25, result.TotalCount);
            pages.AddRange(result.Items);
        }

        // Stable order: the three pages together list every subscriber exactly once.
        Assert.AreEqual(25, pages.Count);
        Assert.AreEqual(25, pages.Select(r => r.ActivityId).Distinct().Count());
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task RegisteredEvents_Search_FiltersEachSectionByNameOrProcessKey(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var (service, commandFactory) = BuildService(fixture, provider);

        await using (var db = await commandFactory.CreateDbContextAsync())
        {
            db.MessageStartEventRegistrations.Add(new MessageStartEventRegistration("order-placed", "order-process"));
            db.MessageStartEventRegistrations.Add(new MessageStartEventRegistration("invoice-sent", "billing"));
            db.SignalStartEventRegistrations.Add(new SignalStartEventRegistration("alert", "order-alerts"));
            db.SignalStartEventRegistrations.Add(new SignalStartEventRegistration("alert", "ops"));
            db.ConditionalStartEventListeners.Add(new ConditionalStartEventListenerState
            {
                Key = "order-watch|c", ProcessDefinitionKey = "order-watch", ActivityId = "c",
                ConditionExpression = "= true", IsRegistered = true
            });
            db.ConditionalStartEventListeners.Add(new ConditionalStartEventListenerState
            {
                Key = "other|c", ProcessDefinitionKey = "other", ActivityId = "c",
                ConditionExpression = "= true", IsRegistered = true
            });
            foreach (var key in new[] { "order-paid/k", "refund/k" })
            {
                db.MessageCorrelations.Add(new MessageCorrelationState { Key = key });
                db.MessageSubscriptions.Add(new MessageSubscription(
                    Guid.NewGuid(), "wait", Guid.NewGuid(), "k")
                { MessageName = key });
            }
            foreach (var name in new[] { "order-cancelled", "shutdown" })
            {
                db.SignalCorrelations.Add(new SignalCorrelationState { SignalName = name });
                db.SignalSubscriptions.Add(new SignalSubscription(
                    Guid.NewGuid(), "wait", Guid.NewGuid())
                { SignalName = name });
            }
            await db.SaveChangesAsync();
        }
        var page = new PageRequest();

        var messageStarts = await service.GetMessageStartEvents(page, ProcessScope.All, search: "order");
        Assert.AreEqual(1, messageStarts.TotalCount);
        Assert.AreEqual("order-placed", messageStarts.Items[0].MessageName);

        // Matches the process key when the name does not.
        var signalStarts = await service.GetSignalStartEvents(page, ProcessScope.All, search: "order");
        Assert.AreEqual(1, signalStarts.TotalCount);
        Assert.AreEqual("order-alerts", signalStarts.Items[0].ProcessDefinitionKey);

        var conditionalStarts = await service.GetConditionalStartEvents(page, ProcessScope.All, search: "order");
        Assert.AreEqual(1, conditionalStarts.TotalCount);
        Assert.AreEqual("order-watch", conditionalStarts.Items[0].ProcessDefinitionKey);

        var messageSubs = await service.GetActiveMessageSubscriptions(page, ProcessScope.All, search: "order");
        Assert.AreEqual(1, messageSubs.TotalCount);
        Assert.AreEqual("order-paid", messageSubs.Items[0].MessageName);

        var signalSubs = await service.GetActiveSignalSubscriptions(page, ProcessScope.All, search: "order");
        Assert.AreEqual(1, signalSubs.TotalCount);
        Assert.AreEqual("order-cancelled", signalSubs.Items[0].SignalName);

        // Blank search lists everything.
        Assert.AreEqual(2, (await service.GetActiveSignalSubscriptions(page, ProcessScope.All, search: " ")).TotalCount);
    }
}
