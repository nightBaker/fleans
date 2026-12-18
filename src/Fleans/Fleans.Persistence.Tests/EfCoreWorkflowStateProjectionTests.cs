using Fleans.Domain.Events;
using Fleans.Domain.States;
using Fleans.Persistence.Tests.Infrastructure;
using Fleans.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleans.Persistence.Tests;

/// <summary>
/// The read model holds a running instance's row only; its details are written once it completes.
/// </summary>
[TestClass]
[TestCategory("Postgres")]
public class EfCoreWorkflowStateProjectionTests : PersistenceTestBase
{
    // Sub-microsecond ticks: finer than Postgres stores, as the clock produces them.
    private static readonly DateTimeOffset At = new DateTimeOffset(2026, 10, 17, 12, 0, 0, TimeSpan.Zero).AddTicks(1234567);

    private static EfCoreWorkflowStateProjection CreateProjection(IPersistenceTestFixture fixture) =>
        new(fixture.CommandFactory, fixture.Provider == PersistenceProvider.Postgres
            ? new PostgresProjectionDetailWriter() : null);

    private static WorkflowInstanceState RunningInstance(Guid instanceId)
    {
        var state = new WorkflowInstanceState();
        state.Initialize(instanceId, null, Guid.NewGuid(), At, businessId: "order-1");
        state.SetParentInfo(Guid.NewGuid(), "callActivity");
        state.Start(At);
        state.AddEntries([new ActivityInstanceEntry(Guid.NewGuid(), "task1", instanceId)]);
        return state;
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task Write_RunningInstance_WritesOnlyItsRow(PersistenceProvider provider)
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var instanceId = Guid.NewGuid();
        var state = RunningInstance(instanceId);

        // Act
        await projection.WriteAsync(instanceId.ToString(), state, version: 1);

        // Assert
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var row = await db.WorkflowInstances.SingleAsync(s => s.Id == instanceId);
        Assert.IsTrue(row.IsStarted);
        Assert.AreEqual("order-1", row.BusinessId);
        Assert.AreEqual(0, await db.WorkflowActivityInstanceEntries.CountAsync(e => e.WorkflowInstanceId == instanceId));
        Assert.AreEqual(0, await db.WorkflowVariableStates.CountAsync(v => v.WorkflowInstanceId == instanceId));
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task Write_FirstProjectionOfARunningInstance_IsOneInsert(PersistenceProvider provider)
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var instanceId = Guid.NewGuid();
        var state = RunningInstance(instanceId);

        // Act
        using var counter = EfCommandCounter.Start();
        await projection.WriteAsync(instanceId.ToString(), state, version: 1);
        var commands = counter.Commands;

        // Assert — one round trip per started instance (#903): no update-then-check-then-insert
        Assert.HasCount(1, commands, string.Join(Environment.NewLine, commands));
        StringAssert.StartsWith(commands[0].TrimStart(), "INSERT");
        Assert.AreEqual(WorkflowInstanceRow.From(state), await projection.ReadRowAsync(instanceId.ToString()));
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task Write_RunningRowAlreadyThere_UpdatesItOnlyPastItsVersion(PersistenceProvider provider)
    {
        // Arrange — the row was written by an earlier projector activation
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var instanceId = Guid.NewGuid();
        var created = new WorkflowInstanceState();
        created.Initialize(instanceId, null, Guid.NewGuid(), At, businessId: "order-1");
        await new EfCoreWorkflowStateProjection(fixture.CommandFactory).WriteAsync(instanceId.ToString(), created, version: 1);
        var started = RunningInstance(instanceId);

        // Act — a reactivated projector writes the same version again (its insert conflicts),
        // then a newer one, then a stale duplicate repeats the older one
        var projection = CreateProjection(fixture);
        await projection.WriteAsync(instanceId.ToString(), created, version: 1);
        await projection.WriteAsync(instanceId.ToString(), started, version: 2);
        await projection.WriteAsync(instanceId.ToString(), created, version: 1);

        // Assert
        Assert.AreEqual(WorkflowInstanceRow.From(started), await projection.ReadRowAsync(instanceId.ToString()));
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var stored = await db.WorkflowInstances.SingleAsync(s => s.Id == instanceId);
        Assert.AreEqual(2, db.Entry(stored).Property<int>(FleanModelConfiguration.ProjectedVersion).CurrentValue);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task Write_CompletingARunningRow_DoesNotLoadDetails(PersistenceProvider provider)
    {
        // Arrange — projected while running: a running row has no details stored
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var instanceId = Guid.NewGuid();
        var state = RunningInstance(instanceId);
        await projection.WriteAsync(instanceId.ToString(), state, version: 2);
        state.CompleteEntry(state.Entries.Single().ActivityInstanceId, At);
        state.Complete(At);

        // Act
        using var counter = EfCommandCounter.Start();
        await projection.WriteAsync(instanceId.ToString(), state, version: 5);
        var commands = counter.Commands;

        // Assert — the row is read, the details are only written (#903)
        Assert.IsFalse(
            commands.Any(c => c.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && (c.Contains("WorkflowActivityInstanceEntries") || c.Contains("WorkflowVariableStates") || c.Contains("WorkflowConditionSequenceStates"))),
            string.Join(Environment.NewLine, commands));
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        Assert.AreEqual(1, await db.WorkflowActivityInstanceEntries.CountAsync(e => e.WorkflowInstanceId == instanceId));
        Assert.AreEqual(1, await db.WorkflowVariableStates.CountAsync(v => v.WorkflowInstanceId == instanceId));
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task Write_CompletingARunningRowThatHasDetails_DiffsAgainstThem(PersistenceProvider provider)
    {
        // Arrange — details stored, then the row set back to running at an older version (not
        // something the projection writes, but it must not fail on it forever)
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var instanceId = Guid.NewGuid();
        var state = RunningInstance(instanceId);
        state.CompleteEntry(state.Entries.Single().ActivityInstanceId, At);
        state.Complete(At);
        await projection.WriteAsync(instanceId.ToString(), state, version: 5);
        await using (var db = await fixture.CommandFactory.CreateDbContextAsync())
            await db.WorkflowInstances.Where(s => s.Id == instanceId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.IsCompleted, false)
                .SetProperty(s => EF.Property<int>(s, FleanModelConfiguration.ProjectedVersion), 1));

        // Act
        await projection.WriteAsync(instanceId.ToString(), state, version: 6);

        // Assert
        Assert.AreEqual(WorkflowInstanceRow.From(state), await projection.ReadRowAsync(instanceId.ToString()));
        await using var check = await fixture.CommandFactory.CreateDbContextAsync();
        Assert.AreEqual(1, await check.WorkflowActivityInstanceEntries.CountAsync(e => e.WorkflowInstanceId == instanceId));
        Assert.AreEqual(1, await check.WorkflowVariableStates.CountAsync(v => v.WorkflowInstanceId == instanceId));
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task ReadRow_ReturnsTheWrittenRow_EqualToTheStates(PersistenceProvider provider)
    {
        // Arrange — inserted, then updated in place
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var instanceId = Guid.NewGuid();
        var state = new WorkflowInstanceState();
        state.Initialize(instanceId, null, Guid.NewGuid(), At, businessId: "order-1");
        await projection.WriteAsync(instanceId.ToString(), state, version: 1);
        state.SetParentInfo(Guid.NewGuid(), "callActivity");
        state.Start(At);

        // Act
        await projection.WriteAsync(instanceId.ToString(), state, version: 2);
        var row = await projection.ReadRowAsync(instanceId.ToString());

        // Assert — the activation repair compares exactly these: equal means no rewrite
        Assert.AreEqual(WorkflowInstanceRow.From(state), row);
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        Assert.AreEqual(1, await db.WorkflowInstances.CountAsync(s => s.Id == instanceId));
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task ReadRow_NoRow_ReturnsNull(PersistenceProvider provider)
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);

        // Act
        var row = await projection.ReadRowAsync(Guid.NewGuid().ToString());

        // Assert
        Assert.IsNull(row);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task Write_CompletedInstance_WritesItsDetailsOnce(PersistenceProvider provider)
    {
        // Arrange — projected while running, then completed
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var instanceId = Guid.NewGuid();
        var state = RunningInstance(instanceId);
        await projection.WriteAsync(instanceId.ToString(), state, version: 2);
        var task = state.Entries.Single();
        state.CompleteEntry(task.ActivityInstanceId, At);
        state.Complete(At);

        // Act — the completing write, and the same version again (a redelivered notification)
        await projection.WriteAsync(instanceId.ToString(), state, version: 5);
        await projection.WriteAsync(instanceId.ToString(), state, version: 5);

        // Assert
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var row = await db.WorkflowInstances
            .Include(s => s.Entries)
            .Include(s => s.VariableStates)
            .SingleAsync(s => s.Id == instanceId);
        Assert.IsTrue(row.IsCompleted);
        Assert.AreEqual(task.ActivityInstanceId, row.Entries.Single().ActivityInstanceId);
        Assert.IsTrue(row.Entries.Single().IsCompleted);
        Assert.HasCount(1, row.VariableStates);
        Assert.AreEqual(WorkflowInstanceRow.From(state), await projection.ReadRowAsync(instanceId.ToString()));
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task WriteBatch_DuplicateAndOlderCompletions_ReadOnlyInstanceRows(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await projection.WriteBatchAsync([
            new ProjectionWrite(first.ToString(), CompletedInstance(first), 5),
            new ProjectionWrite(second.ToString(), CompletedInstance(second), 5)
        ]);

        using var counter = EfCommandCounter.Start();
        await projection.WriteBatchAsync([
            new ProjectionWrite(first.ToString(), CompletedInstance(first), 5),
            new ProjectionWrite(second.ToString(), CompletedInstance(second), 4)
        ]);

        var commands = counter.Commands;
        Assert.HasCount(1, commands, string.Join(Environment.NewLine, commands));
        StringAssert.StartsWith(commands[0].TrimStart(), "SELECT");
        StringAssert.Contains(commands[0], "WorkflowInstances");
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task WriteBatch_ReplayDoesNotSuppressNewerCompletionInSameBatch(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var replay = CompletedInstance(Guid.NewGuid());
        var update = CompletedInstance(Guid.NewGuid());
        await projection.WriteBatchAsync([
            new ProjectionWrite(replay.Id.ToString(), replay, 5),
            new ProjectionWrite(update.Id.ToString(), update, 5)
        ]);

        var newer = CompletedInstance(update.Id);
        await projection.WriteBatchAsync([
            new ProjectionWrite(replay.Id.ToString(), CompletedInstance(replay.Id), 5),
            new ProjectionWrite(update.Id.ToString(), newer, 6)
        ]);

        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var entries = await db.WorkflowActivityInstanceEntries.ToDictionaryAsync(e => e.WorkflowInstanceId);
        Assert.AreEqual(replay.Entries.Single().ActivityInstanceId, entries[replay.Id].ActivityInstanceId);
        Assert.AreEqual(newer.Entries.Single().ActivityInstanceId, entries[update.Id].ActivityInstanceId);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task Write_ActivityWithoutInstanceId_UsesProjectedInstanceId(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var state = RunningInstance(Guid.NewGuid());
        var activityId = Guid.NewGuid();
        state.AddEntries([new ActivityInstanceEntry(activityId, "task2", Guid.Empty)]);
        foreach (var activity in state.Entries)
            state.CompleteEntry(activity.ActivityInstanceId, At);
        state.Complete(At);

        await projection.WriteAsync(state.Id.ToString(), state, version: 1);

        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var saved = await db.WorkflowActivityInstanceEntries.SingleAsync(e => e.ActivityInstanceId == activityId);
        Assert.AreEqual(state.Id, saved.WorkflowInstanceId);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task WriteBatch_CompletedDetailsKeepTheirInstancesRetentionTimestamp(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var writes = new List<ProjectionWrite>();
        foreach (var completedAt in new[] { At, At.AddMonths(1) })
        {
            var state = RunningInstance(Guid.NewGuid());
            var gateway = Guid.NewGuid();
            state.AddConditionSequenceStates(gateway, ["flow"]);
            state.SetConditionSequenceResult(gateway, "flow", true);
            state.CompleteEntry(state.Entries.Single().ActivityInstanceId, completedAt);
            state.Complete(completedAt);
            writes.Add(new ProjectionWrite(state.Id.ToString(), state, 1));
        }

        await projection.WriteBatchAsync(writes);

        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var rows = await db.WorkflowInstances
            .Include(s => s.Entries)
            .Include(s => s.VariableStates)
            .Include(s => s.ConditionSequenceStates)
            .AsSplitQuery()
            .ToListAsync();
        Assert.HasCount(2, rows);
        foreach (var row in rows)
        {
            var original = writes.Single(w => w.State.Id == row.Id).State;
            // SQLite retains all ticks on details. PostgreSQL timestamps have microsecond precision.
            var expected = provider == PersistenceProvider.Sqlite
                ? original.CompletedAt!.Value
                : WorkflowInstanceRow.From(original).CompletedAt!.Value;
            Assert.AreEqual(expected, RetentionTimestamp(row.Entries.Single()));
            Assert.AreEqual(expected, RetentionTimestamp(row.VariableStates.Single()));
            Assert.AreEqual(expected, RetentionTimestamp(row.ConditionSequenceStates.Single()));
        }

        DateTimeOffset RetentionTimestamp<T>(T detail) where T : class
        {
            return db.Entry(detail).Property<DateTimeOffset>(IReadModelRetention.InstanceCompletedAt).CurrentValue;
        }
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task Write_OlderVersion_DoesNotRollTheRowBack(PersistenceProvider provider)
    {
        // Arrange — the row already reflects version 5 (started, completed)
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var instanceId = Guid.NewGuid();
        var completed = RunningInstance(instanceId);
        completed.CompleteEntry(completed.Entries.Single().ActivityInstanceId, At);
        completed.Complete(At);
        await projection.WriteAsync(instanceId.ToString(), completed, version: 5);
        var older = new WorkflowInstanceState();
        older.Initialize(instanceId, null, Guid.NewGuid(), At, businessId: "order-1");

        // Act — a late write of an older state (a stale projector activation), running and completed
        await projection.WriteAsync(instanceId.ToString(), older, version: 1);
        await projection.WriteAsync(instanceId.ToString(), completed, version: 4);

        // Assert
        Assert.AreEqual(WorkflowInstanceRow.From(completed), await projection.ReadRowAsync(instanceId.ToString()));
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var stored = await db.WorkflowInstances.SingleAsync(s => s.Id == instanceId);
        Assert.AreEqual(5, db.Entry(stored).Property<int>(FleanModelConfiguration.ProjectedVersion).CurrentValue);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task Write_CompletedInstance_NewerVersionUpdatesVariablesAndConditions(PersistenceProvider provider)
    {
        // Arrange — a completed instance with a variable and two condition results
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var instanceId = Guid.NewGuid();
        var state = RunningInstance(instanceId);
        var gateway = Guid.NewGuid();
        state.AddConditionSequenceStates(gateway, ["flowA", "flowB"]);
        state.SetConditionSequenceResult(gateway, "flowA", true);
        var scope = state.GetRootVariablesId();
        state.MergeState(scope, Variables(("x", 1)));
        state.CompleteEntry(state.Entries.Single().ActivityInstanceId, At);
        state.Complete(At);
        await projection.WriteAsync(instanceId.ToString(), state, version: 5);

        // Act — a post-completion append changed a variable and a condition result
        state.MergeState(scope, Variables(("x", 2)));
        state.SetConditionSequenceResult(gateway, "flowB", true);
        await projection.WriteAsync(instanceId.ToString(), state, version: 6);

        // Assert
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var row = await db.WorkflowInstances
            .Include(s => s.VariableStates)
            .Include(s => s.ConditionSequenceStates)
            .SingleAsync(s => s.Id == instanceId);
        Assert.AreEqual(2L, Convert.ToInt64(((IDictionary<string, object?>)row.VariableStates.Single().Variables)["x"]));
        Assert.HasCount(2, row.ConditionSequenceStates);
        Assert.IsTrue(row.ConditionSequenceStates.All(c => c.Result));
    }

    private static WorkflowInstanceState CompletedInstance(Guid instanceId)
    {
        var state = RunningInstance(instanceId);
        state.CompleteEntry(state.Entries.Single().ActivityInstanceId, At);
        state.Complete(At);
        return state;
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task WriteBatch_ManyInstances_WritesEachAsItsOwnWriteWould(PersistenceProvider provider)
    {
        // Arrange — rows already stored for half the instances, none for the others
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var storedRunning = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToList();
        var storedCompleting = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToList();
        var newRunning = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToList();
        var newCompleted = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToList();
        await projection.WriteBatchAsync(storedRunning.Concat(storedCompleting)
            .Select(id => new ProjectionWrite(id.ToString(), Created(id), 1)).ToList());

        var writes = storedRunning.Select(id => new ProjectionWrite(id.ToString(), RunningInstance(id), 2))
            .Concat(storedCompleting.Select(id => new ProjectionWrite(id.ToString(), CompletedInstance(id), 4)))
            .Concat(newRunning.Select(id => new ProjectionWrite(id.ToString(), RunningInstance(id), 2)))
            .Concat(newCompleted.Select(id => new ProjectionWrite(id.ToString(), CompletedInstance(id), 4)))
            .ToList();

        // Act
        await projection.WriteBatchAsync(writes);

        // Assert — every row equals its state's, at its version; completed ones carry their details
        foreach (var write in writes)
            Assert.AreEqual(WorkflowInstanceRow.From(write.State), await projection.ReadRowAsync(write.GrainId));
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var rows = await db.WorkflowInstances.Include(s => s.Entries).ToListAsync();
        Assert.HasCount(40, rows);
        foreach (var row in rows)
        {
            var expected = writes.Single(w => w.GrainId == row.Id.ToString());
            Assert.AreEqual(expected.Version, db.Entry(row).Property<int>(FleanModelConfiguration.ProjectedVersion).CurrentValue);
            Assert.HasCount(row.IsCompleted ? 1 : 0, row.Entries);
        }
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task WriteBatch_UpdatesExistingActivitiesAlongsideFirstCompletions(PersistenceProvider provider)
    {
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var first = CompletedInstance(Guid.NewGuid());
        var second = CompletedInstance(Guid.NewGuid());
        var added = CompletedInstance(Guid.NewGuid());
        await projection.WriteBatchAsync([
            new ProjectionWrite(first.Id.ToString(), first, 1),
            new ProjectionWrite(second.Id.ToString(), second, 1)
        ]);

        first.Entries.Single().SetActivityType("userTask");
        second.Entries.Single().SetActivityType("serviceTask");
        await projection.WriteBatchAsync([
            new ProjectionWrite(first.Id.ToString(), first, 2),
            new ProjectionWrite(added.Id.ToString(), added, 1),
            new ProjectionWrite(second.Id.ToString(), second, 2)
        ]);

        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var entries = await db.WorkflowActivityInstanceEntries.ToDictionaryAsync(e => e.WorkflowInstanceId);
        Assert.AreEqual("userTask", entries[first.Id].ActivityType);
        Assert.AreEqual("serviceTask", entries[second.Id].ActivityType);
        Assert.AreEqual(added.Entries.Single().ActivityInstanceId, entries[added.Id].ActivityInstanceId);
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task WriteBatch_OlderAndNewerOfOneInstance_KeepsTheNewer(PersistenceProvider provider)
    {
        // Arrange — two instances, each projected twice in the batch: newer first for one, older
        // first for the other; a third whose stored row is ahead of the batch's projection.
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        var projection = CreateProjection(fixture);
        var newerFirst = Guid.NewGuid();
        var olderFirst = Guid.NewGuid();
        var ahead = Guid.NewGuid();
        var aheadState = CompletedInstance(ahead);
        await projection.WriteAsync(ahead.ToString(), aheadState, version: 5);
        var newerFirstState = CompletedInstance(newerFirst);
        var olderFirstState = RunningInstance(olderFirst);

        // Act
        await projection.WriteBatchAsync(
        [
            new(newerFirst.ToString(), newerFirstState, 3),
            new(newerFirst.ToString(), Created(newerFirst), 1),
            new(olderFirst.ToString(), Created(olderFirst), 1),
            new(olderFirst.ToString(), olderFirstState, 2),
            new(ahead.ToString(), RunningInstance(ahead), 4),
        ]);

        // Assert — no row moved backwards
        Assert.AreEqual(WorkflowInstanceRow.From(newerFirstState), await projection.ReadRowAsync(newerFirst.ToString()));
        Assert.AreEqual(WorkflowInstanceRow.From(olderFirstState), await projection.ReadRowAsync(olderFirst.ToString()));
        Assert.AreEqual(WorkflowInstanceRow.From(aheadState), await projection.ReadRowAsync(ahead.ToString()));
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var versions = await db.WorkflowInstances
            .Select(s => new { s.Id, Version = EF.Property<int>(s, FleanModelConfiguration.ProjectedVersion) })
            .ToDictionaryAsync(s => s.Id, s => s.Version);
        Assert.AreEqual(3, versions[newerFirst]);
        Assert.AreEqual(2, versions[olderFirst]);
        Assert.AreEqual(5, versions[ahead]);
    }

    /// <summary>An instance just created: not started, no entries.</summary>
    private static WorkflowInstanceState Created(Guid instanceId)
    {
        var state = new WorkflowInstanceState();
        state.Initialize(instanceId, null, Guid.NewGuid(), At, businessId: "order-1");
        return state;
    }

    private static System.Dynamic.ExpandoObject Variables(params (string Key, object Value)[] values)
    {
        var expando = new System.Dynamic.ExpandoObject();
        var dict = (IDictionary<string, object?>)expando;
        foreach (var (key, value) in values)
            dict[key] = value;
        return expando;
    }

    [DataTestMethod]
    [DataRow(PersistenceProvider.Sqlite)]
    [DataRow(PersistenceProvider.Postgres)]
    public async Task WorkflowInstanceRow_CoversEveryMappedScalarColumn(PersistenceProvider provider)
    {
        // A column mapped on the state but missing from the row would never be written for a
        // running instance, nor compared on activation.
        await using var fixture = await TestFixtureFactory.CreateAsync(provider);
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var entityType = db.Model.FindEntityType(typeof(WorkflowInstanceState))!;

        var mapped = entityType.GetProperties()
            .Where(p => !p.IsPrimaryKey() && p.Name != FleanModelConfiguration.ProjectedVersion)
            .Select(p => p.Name)
            .Order()
            .ToList();
        var row = typeof(WorkflowInstanceRow).GetProperties()
            .Where(p => p.Name != "EqualityContract")
            .Select(p => p.Name)
            .Order()
            .ToList();

        CollectionAssert.AreEqual(mapped, row);
    }

    [TestMethod]
    public async Task Copy_ConcurrentDeliveryOfSameCompletion_PersistsOneSetOfDetails()
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(PersistenceProvider.Postgres);
        await using var services = new ServiceCollection()
            .AddPostgresPersistence(PgConnectionString)
            .BuildServiceProvider();
        Assert.IsInstanceOfType<PostgresProjectionDetailWriter>(services.GetRequiredService<IProjectionDetailWriter>());
        var projection = services.GetRequiredService<IWorkflowStateProjection>();
        var state = RunningInstance(Guid.NewGuid());
        var activityId = state.Entries.Single().ActivityInstanceId;
        state.CompleteEntry(activityId, At);
        state.Complete(At);
        var id = state.Id.ToString();

        // Act
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => projection.WriteAsync(id, state, 5)));

        // Assert
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        var saved = await db.WorkflowInstances.Include(x => x.Entries).Include(x => x.VariableStates).SingleAsync();
        Assert.AreEqual(activityId, saved.Entries.Single().ActivityInstanceId);
        Assert.AreEqual(state.GetRootVariablesId(), saved.VariableStates.Single().Id);
        Assert.AreEqual(5, db.Entry(saved).Property<int>(FleanModelConfiguration.ProjectedVersion).CurrentValue);
    }

    [TestMethod]
    public async Task Copy_MatchesEfAndRollsBackOnLastTableFailure()
    {
        // Arrange
        await using var fixture = await TestFixtureFactory.CreateAsync(PersistenceProvider.Postgres);
        var projection = CreateProjection(fixture);
        var writes = new List<ProjectionWrite>();
        for (int i = 0; i < 12; i++)
        {
            var id = Guid.NewGuid();
            var state = RunningInstance(id);
            var g = Guid.NewGuid();
            state.AddConditionSequenceStates(g, ["chosen", "other"]);
            state.SetConditionSequenceResult(g, "chosen", true);
            state.MergeState(state.GetRootVariablesId(), Variables(("кириллица", "тест\n" + i), ("index", i)));
            state.CompleteEntry(state.Entries.Single().ActivityInstanceId, At.AddMonths(i));
            state.Complete(At.AddMonths(i));
            writes.Add(new ProjectionWrite(id.ToString(), state, 5));
        }
        await using var db = await fixture.CommandFactory.CreateDbContextAsync();
        async Task<string> Snapshot()
        {
            await db.Database.OpenConnectionAsync();
            try
            {
                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText = """
                    SELECT string_agg(v, E'\n' ORDER BY v) FROM (
                      SELECT 'i' || to_jsonb(t)::text v FROM "WorkflowInstances" t UNION ALL
                      SELECT 'a' || to_jsonb(t)::text FROM "WorkflowActivityInstanceEntries" t UNION ALL
                      SELECT 'v' || to_jsonb(t)::text FROM "WorkflowVariableStates" t UNION ALL
                      SELECT 'c' || to_jsonb(t)::text FROM "WorkflowConditionSequenceStates" t
                    ) q
                    """;
                return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }
        var before = await Snapshot();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"WorkflowConditionSequenceStates\" ADD CONSTRAINT fail_last CHECK (false) NOT VALID");
        try
        {
            // Act & Assert — a failure in the last table rolls back the entire batch
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => projection.WriteBatchAsync(writes));
            Assert.AreEqual(before, await Snapshot());
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"WorkflowConditionSequenceStates\" DROP CONSTRAINT fail_last");
        }

        // Act — write the same batch twice
        await projection.WriteBatchAsync(writes);
        var copy = await Snapshot();
        await projection.WriteBatchAsync(writes);

        // Assert — replay is idempotent and COPY matches the tracked writer
        Assert.AreNotEqual(before, copy);
        Assert.AreEqual(copy, await Snapshot());
        await db.Database.ExecuteSqlRawAsync("TRUNCATE \"WorkflowInstances\", \"WorkflowActivityInstanceEntries\", \"WorkflowVariableStates\", \"WorkflowConditionSequenceStates\"");
        Assert.AreEqual(before, await Snapshot());
        var original = new EfCoreWorkflowStateProjection(fixture.CommandFactory);
        await original.WriteBatchAsync(writes);
        Assert.AreEqual(copy, await Snapshot());
    }
}
