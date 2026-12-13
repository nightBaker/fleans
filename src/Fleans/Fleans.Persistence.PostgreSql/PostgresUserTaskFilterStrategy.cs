using Fleans.Domain.States;
using Fleans.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Fleans.Persistence.PostgreSql;

/// <summary>
/// PostgreSQL implementation of <see cref="IUserTaskFilterStrategy"/>. Pushes the
/// assignee/candidateGroup filter to SQL via <c>FromSqlInterpolated</c>.
///
/// On PostgreSQL <c>CandidateUsers</c>/<c>CandidateGroups</c> are <c>text[]</c>
/// (<see cref="PostgresModelCustomizer"/>). The filter matches one element with
/// <c>@&gt; ARRAY[x]</c>, which the partial GIN indexes serve (#1222); <c>x = ANY(...)</c> would
/// not use them. Raw SQL is used because LINQ against these columns goes through the
/// value converter (see §6.1 in #415 design plan).
/// </summary>
public sealed class PostgresUserTaskFilterStrategy : IUserTaskFilterStrategy
{
    public bool PushesToSql => true;

    // Path C: use FromSqlInterpolated to push the array containment filter to PostgreSQL.
    // Sieve sort + additional LINQ WHERE clauses compose correctly on top of FromSqlInterpolated.
    //
    // CQRS carve-out (see #661): parameter type stays FleanQueryDbContext rather than
    // IFleanQueryContext because FromSqlInterpolated is an EF Core extension on
    // DbSet<TEntity>, not IQueryable<T>. The interface deliberately exposes IQueryable<T>
    // only — see IFleanQueryContext xmldoc.
    public IQueryable<UserTaskState> GetFilteredBase(
        FleanQueryDbContext db, string? assignee, string? candidateGroup)
    {
        if (assignee is not null && candidateGroup is not null)
        {
            return db.UserTasks.FromSqlInterpolated(
                $"""SELECT * FROM "UserTasks" WHERE ("Assignee" = {assignee} OR "ClaimedBy" = {assignee} OR "CandidateUsers" @> ARRAY[{assignee}]::text[]) AND "CandidateGroups" @> ARRAY[{candidateGroup}]::text[]""");
        }
        if (assignee is not null)
        {
            return db.UserTasks.FromSqlInterpolated(
                $"""SELECT * FROM "UserTasks" WHERE "Assignee" = {assignee} OR "ClaimedBy" = {assignee} OR "CandidateUsers" @> ARRAY[{assignee}]::text[]""");
        }
        if (candidateGroup is not null)
        {
            return db.UserTasks.FromSqlInterpolated(
                $"""SELECT * FROM "UserTasks" WHERE "CandidateGroups" @> ARRAY[{candidateGroup}]::text[]""");
        }
        return db.UserTasks.AsQueryable();
    }
}
