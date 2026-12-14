using Fleans.Domain.Events;
using Fleans.Domain.States;
using Fleans.Persistence.Events;
using Fleans.Persistence.PostgreSql;
using Fleans.Persistence.Sqlite;
using Fleans.Persistence.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Orleans.Serialization;

namespace Fleans.Persistence.Tests;

/// <summary>
/// <see cref="EfCoreEventStore"/> through the <see cref="EventStoreContractTests"/> on every
/// journal provider, each on a database of its own holding only the journal — the separate-store
/// layout of <c>ConnectionStrings:fleans-journal</c> (#879).
/// </summary>
internal static class EfCoreEventStoreFactory
{
    private static readonly Serializer Serializer =
        new ServiceCollection().AddSerializer().BuildServiceProvider().GetRequiredService<Serializer>();

    public static EfCoreEventStore Create(IDbContextFactory<FleanJournalDbContext> factory, int maxEventsPerLoad) =>
        new(factory, Serializer, Options.Create(new FleansPersistenceOptions { MaxEventsPerLoad = maxEventsPerLoad }));
}

[TestClass]
public class EfCoreSqliteEventStoreContractTests : EventStoreContractTests
{
    private SqliteConnection? _connection;
    private ServiceProvider? _services;

    protected override async Task<IEventStore> CreateStoreAsync(int maxEventsPerLoad = 1000)
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddEfCorePersistence(options => options.UseFleansSqlite(_connection));
        _services = services.BuildServiceProvider();
        var factory = _services.GetRequiredService<IDbContextFactory<FleanJournalDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            SqliteSchemaInitializer.EnsureCreatedIgnoreRaces(db.Database);
        }
        return EfCoreEventStoreFactory.Create(factory, maxEventsPerLoad);
    }

    [TestMethod]
    public async Task VersionConflict_ReturnsCleanContextToPool()
    {
        var store = await CreateStoreAsync();
        var factory = _services!.GetRequiredService<IDbContextFactory<FleanJournalDbContext>>();
        Guid contextId;
        await using (var db = await factory.CreateDbContextAsync())
            contextId = db.ContextId.InstanceId;

        var id = Guid.NewGuid();
        Assert.IsTrue(await store.AppendEventsAsync(id, [new ExecutionStarted()], 0, Guid.NewGuid()));
        Assert.IsFalse(await store.AppendEventsAsync(id, [new ExecutionStarted()], 0, Guid.NewGuid()));

        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.AreEqual(contextId, db.ContextId.InstanceId);
            Assert.IsFalse(db.ChangeTracker.Entries().Any());
        }

        Assert.IsTrue(await store.AppendEventsAsync(id, [new WorkflowCompleted()], 1, Guid.NewGuid()));
        Assert.HasCount(2, await store.ReadEventsAsync(id, 0));
    }

    [TestMethod]
    public async Task DeleteInstance_FailedSnapshotDelete_RollsBackAndAllowsRetry()
    {
        var store = await CreateStoreAsync();
        var id = Guid.NewGuid();
        var state = new WorkflowInstanceState();
        state.Initialize(id, null, Guid.NewGuid(), DateTimeOffset.UtcNow);
        Assert.IsTrue(await store.AppendEventsAsync(id, [new ExecutionStarted()], 0, Guid.NewGuid()));
        await store.WriteSnapshotAsync(id, 1, state);

        await using var command = _connection!.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER fail_delete BEFORE DELETE ON WorkflowSnapshots
            BEGIN SELECT RAISE(ABORT, 'snapshot delete failed'); END;
            """;
        await command.ExecuteNonQueryAsync();
        await Assert.ThrowsExactlyAsync<SqliteException>(() => store.DeleteInstanceAsync(id));
        Assert.HasCount(1, await store.ReadEventsAsync(id, 0));
        Assert.AreEqual(1, (await store.ReadSnapshotAsync(id)).Version);

        command.CommandText = "DROP TRIGGER fail_delete";
        await command.ExecuteNonQueryAsync();
        await store.DeleteInstanceAsync(id);
        Assert.HasCount(0, await store.ReadEventsAsync(id, 0));
        Assert.IsNull((await store.ReadSnapshotAsync(id)).State);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_services is not null)
            await _services.DisposeAsync();
        if (_connection is not null)
            await _connection.DisposeAsync();
    }
}

/// <summary>
/// A journal-only PostgreSQL database per class, migrated by the journal migrations alone — and on
/// Citus, distributed by <see cref="CitusJournal.DistributeAsync"/> as at startup. Tables are
/// truncated before each test.
/// </summary>
public abstract class PostgresJournalContractTestsBase : EventStoreContractTests
{
    private static readonly Dictionary<Type, (string Image, string Database, NpgsqlDataSource DataSource)> s_databases = new();

    /// <summary>Not the default 128: the configured count is the one applied.</summary>
    protected const int CitusShardCount = 32;

    protected static async Task CreateDatabaseAsync(Type testClass, string image, bool citus)
    {
        if (!PostgresContainerFixture.IsEnabled) return;

        var database = $"fleans_journal_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(PostgresContainerFixture.AdminConnectionString(image)))
        {
            await admin.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            await cmd.ExecuteNonQueryAsync();
        }

        var dataSource = NpgsqlDataSource.Create(PostgresContainerFixture.BuildConnectionString(image, database));
        if (citus)
        {
            await using var cmd = dataSource.CreateCommand("CREATE EXTENSION IF NOT EXISTS citus");
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var db = new FleanJournalDbContext(PersistenceTestBase.BuildJournalOptions(dataSource)))
        {
            await db.Database.MigrateAsync();
            if (citus)
                await CitusJournal.DistributeAsync(db, CitusShardCount);
        }

        s_databases[testClass] = (image, database, dataSource);
    }

    protected static async Task DropDatabaseAsync(Type testClass)
    {
        if (!s_databases.Remove(testClass, out var entry)) return;

        await entry.DataSource.DisposeAsync();
        await using var admin = new NpgsqlConnection(PostgresContainerFixture.AdminConnectionString(entry.Image));
        await admin.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{entry.Database}\" WITH (FORCE)", admin);
        await cmd.ExecuteNonQueryAsync();
    }

    protected NpgsqlDataSource DataSource => s_databases[GetType()].DataSource;

    protected override async Task<IEventStore> CreateStoreAsync(int maxEventsPerLoad = 1000)
    {
        if (!PostgresContainerFixture.IsEnabled)
            Assert.Inconclusive("FLEANS_PG_TESTS != 1 — skipping the PostgreSQL journal contract run.");

        await using (var cmd = DataSource.CreateCommand("TRUNCATE TABLE \"WorkflowEventBatches\", \"WorkflowSnapshots\""))
        {
            await cmd.ExecuteNonQueryAsync();
        }
        return EfCoreEventStoreFactory.Create(
            new TestJournalDbContextFactory(PersistenceTestBase.BuildJournalOptions(DataSource)), maxEventsPerLoad);
    }
}

[TestClass]
[TestCategory("Postgres")]
public class EfCorePostgresEventStoreContractTests : PostgresJournalContractTestsBase
{
    [TestMethod]
    public async Task ConcurrentAppends_SingleSlotPool_IsolatesInstances()
    {
        if (!PostgresContainerFixture.IsEnabled)
            Assert.Inconclusive("FLEANS_PG_TESTS != 1");

        var services = new ServiceCollection();
        services.AddPooledDbContextFactory<FleanJournalDbContext>(
            options => options.UseFleansPostgresJournal(DataSource), poolSize: 1);
        await using var provider = services.BuildServiceProvider();
        var store = EfCoreEventStoreFactory.Create(
            provider.GetRequiredService<IDbContextFactory<FleanJournalDbContext>>(), 1000);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            var id = Guid.NewGuid();
            Assert.IsTrue(await store.AppendEventsAsync(id, [new WorkflowStarted(id, "p1", Guid.NewGuid())], 0, Guid.NewGuid()));
            Assert.IsTrue(await store.AppendEventsAsync(id, [new WorkflowCompleted()], 1, Guid.NewGuid()));
            var events = await store.ReadEventsAsync(id, 0);
            Assert.HasCount(2, events);
            Assert.AreEqual(id, ((WorkflowStarted)events[0]).InstanceId);
            Assert.IsInstanceOfType<WorkflowCompleted>(events[1]);
        }));
    }

    [ClassInitialize]
    public static Task InitAsync(TestContext _) =>
        CreateDatabaseAsync(typeof(EfCorePostgresEventStoreContractTests), PostgresContainerFixture.PostgresImage, citus: false);

    [ClassCleanup]
    public static Task CleanupAsync() => DropDatabaseAsync(typeof(EfCorePostgresEventStoreContractTests));
}

[TestClass]
[TestCategory("Postgres")]
public class EfCoreCitusEventStoreContractTests : PostgresJournalContractTestsBase
{
    [ClassInitialize]
    public static Task InitAsync(TestContext _) =>
        CreateDatabaseAsync(typeof(EfCoreCitusEventStoreContractTests), PostgresContainerFixture.CitusImage, citus: true);

    [ClassCleanup]
    public static Task CleanupAsync() => DropDatabaseAsync(typeof(EfCoreCitusEventStoreContractTests));

    [TestMethod]
    public async Task JournalTables_AreDistributedByInstanceId_AndColocated()
    {
        if (!PostgresContainerFixture.IsEnabled)
            Assert.Inconclusive("FLEANS_PG_TESTS != 1 — skipping the Citus journal run.");

        // Applying the schema again (every silo does at startup) leaves distributed tables as they
        // are — a changed shard count does not reshard them.
        await using (var db = new FleanJournalDbContext(PersistenceTestBase.BuildJournalOptions(DataSource)))
            await CitusJournal.DistributeAsync(db, CitusShardCount * 2);

        await using var cmd = DataSource.CreateCommand(
            """
            SELECT table_name::text, distribution_column, shard_count, colocation_id
            FROM citus_tables
            WHERE table_name IN ('"WorkflowEventBatches"'::regclass, '"WorkflowSnapshots"'::regclass)
            ORDER BY table_name::text
            """);
        var rows = new List<(string Table, string Column, int Shards, int Colocation)>();
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                rows.Add((reader.GetString(0), reader.GetString(1),
                    Convert.ToInt32(reader.GetValue(2)), Convert.ToInt32(reader.GetValue(3))));
        }

        Assert.HasCount(2, rows);
        Assert.IsTrue(rows.All(r => r.Column == "InstanceId" && r.Shards == CitusShardCount),
            string.Join("; ", rows));
        Assert.AreEqual(rows[0].Colocation, rows[1].Colocation, "snapshots must be colocated with their journal");
    }
}
