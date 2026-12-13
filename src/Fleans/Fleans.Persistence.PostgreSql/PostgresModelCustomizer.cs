using Fleans.Domain.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Fleans.Persistence.PostgreSql;

/// <summary>
/// PostgreSQL-specific model customizer applied on top of the shared Fleans model.
///
/// <para>
/// The shared model already stores <see cref="DateTimeOffset"/> properties natively (no
/// string converter), which is correct for PostgreSQL where they map to <c>timestamptz</c>.
/// Most JSON columns stay <c>text</c>, matching the SQLite layout.
/// </para>
///
/// <para>
/// <c>UserTasks.CandidateUsers</c> / <c>CandidateGroups</c> are <c>text[]</c> here (#1222), with
/// partial GIN indexes over live tasks, so the inbox candidate filter
/// (<see cref="PostgresUserTaskFilterStrategy"/>, <c>@&gt;</c>) is served by an index.
/// SQLite keeps them as JSON text and filters in memory.
/// </para>
///
/// <para>
/// This customizer also gives <c>ReplaceService&lt;IModelCustomizer, PostgresModelCustomizer&gt;()</c>
/// a distinct EF Core model-cache key, preventing any cross-provider model bleed in processes
/// that register both providers (e.g. integration tests).
/// </para>
/// </summary>
internal sealed class PostgresModelCustomizer : RelationalModelCustomizer
{
    // Same predicate as the shared inbox indexes (FleanModelConfiguration): Created = 0, Claimed = 1.
    private const string LiveTasks = "\"TaskState\" IN (0, 1)";

    private static readonly ValueConverter<IReadOnlyList<string>, string[]> TextArrayConverter =
        new(v => v.ToArray(), v => v.ToList());

    private static readonly ValueComparer<IReadOnlyList<string>> TextArrayComparer =
        new(
            (a, b) => a!.SequenceEqual(b!),
            v => v.Aggregate(0, (hash, s) => HashCode.Combine(hash, s.GetHashCode())),
            v => v.ToList());

    public PostgresModelCustomizer(ModelCustomizerDependencies dependencies)
        : base(dependencies)
    {
    }

    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);

        // The journal model has no UserTasks; configuring the entity would add it.
        if (context is FleanJournalDbContext)
            return;

        modelBuilder.Entity<UserTaskState>(entity =>
        {
            UseTextArray(entity.Property(e => e.CandidateUsers));
            UseTextArray(entity.Property(e => e.CandidateGroups));

            entity.HasIndex(e => e.CandidateUsers).HasMethod("gin").HasFilter(LiveTasks);
            entity.HasIndex(e => e.CandidateGroups).HasMethod("gin").HasFilter(LiveTasks);
        });
    }

    private static void UseTextArray(PropertyBuilder<IReadOnlyList<string>> property) =>
        property.HasConversion(TextArrayConverter, TextArrayComparer).HasColumnType("text[]");
}
