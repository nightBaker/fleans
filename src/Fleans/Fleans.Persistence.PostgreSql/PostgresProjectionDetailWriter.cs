using Fleans.Domain.Events;
using Fleans.Domain.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Fleans.Persistence.PostgreSql;

/// <summary>Stream first-completion details without tracking every activity in EF.</summary>
public sealed class PostgresProjectionDetailWriter : IProjectionDetailWriter
{
    public async Task<bool> TryInsertAsync(FleanCommandDbContext db,
        IReadOnlyList<(Guid Id, ProjectionWrite Write)> batch)
    {
        var pg = (NpgsqlConnection)db.Database.GetDbConnection();
        try
        {
            await CopyDetails<ActivityInstanceEntry>(db, pg, batch, s => s.Entries);
            await CopyDetails<WorkflowVariablesState>(db, pg, batch, s => s.VariableStates);
            await CopyDetails<ConditionSequenceState>(db, pg, batch, s => s.ConditionSequenceStates);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    private static async Task CopyDetails<T>(FleanCommandDbContext db, NpgsqlConnection pg,
        IReadOnlyList<(Guid Id, ProjectionWrite Write)> batch, Func<WorkflowInstanceState, IEnumerable<T>> select)
        where T : class
    {
        if (!batch.Any(x => select(x.Write.State).Any()))
            return;
        var entity = db.Model.FindEntityType(typeof(T))!;
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        var sql = db.GetService<ISqlGenerationHelper>();
        var columns = entity.GetProperties().Select(p => (
            Name: sql.DelimitIdentifier(p.GetColumnName(table)!),
            Property: p.Name,
            Getter: p.IsShadowProperty() ? null : p.GetGetter(),
            Mapping: p.GetRelationalTypeMapping())).ToArray();
        var tableName = sql.DelimitIdentifier(table.Name, table.Schema);
        var names = string.Join(", ", columns.Select(c => c.Name));
        var command = $"COPY {tableName} ({names}) FROM STDIN (FORMAT BINARY)";
        await using var writer = await pg.BeginBinaryImportAsync(command);
        foreach (var (id, write) in batch)
        {
            foreach (var item in select(write.State))
            {
                await writer.StartRowAsync();
                foreach (var col in columns)
                {
                    object? value = col.Property switch
                    {
                        nameof(ActivityInstanceEntry.WorkflowInstanceId) => id,
                        IReadModelRetention.InstanceCompletedAt => write.State.CompletedAt!.Value,
                        _ when col.Getter is not null => col.Getter.GetClrValue(item),
                        _ => throw new InvalidOperationException($"No COPY value for {tableName}.{col.Name}")
                    };
                    if (col.Mapping.Converter is { } converter) value = converter.ConvertToProvider(value);
                    if (value == null) await writer.WriteNullAsync();
                    else await writer.WriteAsync(value, col.Mapping.StoreTypeNameBase);
                }
            }
        }
        await writer.CompleteAsync();
    }
}
