using Fleans.Domain.States;
using Fleans.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Fleans.Persistence.PostgreSql;

/// <summary>
/// PostgreSQL implementation of <see cref="IUserTaskFilterStrategy"/>. Pushes the
/// assignee/candidateGroup filter to SQL via <c>FromSqlInterpolated</c>.
///
/// <c>CandidateUsers</c>/<c>CandidateGroups</c> are JSON arrays stored as <c>text</c> (EF Core
/// value converter). The filter casts them to <c>jsonb</c> and matches one element with
/// <c>@&gt;</c>, which the partial GIN expression indexes on <c>("CandidateUsers"::jsonb)</c> /
/// <c>("CandidateGroups"::jsonb)</c> serve (migration <c>AddUserTaskInboxIndexes</c>, #1222).
/// The SQL must keep exactly that expression, or Postgres cannot use the indexes. Raw SQL is
/// needed because LINQ against these columns goes through the value converter (see §6.1 in
/// #415 design plan). <c>@&gt;</c> compares whole JSON strings, so <c>alice</c> never matches
/// <c>alice2</c> and <c>%</c> / <c>_</c> / quotes need no escaping.
/// </summary>
public sealed class PostgresUserTaskFilterStrategy : IUserTaskFilterStrategy
{
    public bool PushesToSql => true;

    // Path C: use FromSqlInterpolated to push the jsonb containment filter to PostgreSQL.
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
                $"""SELECT * FROM "UserTasks" WHERE ("Assignee" = {assignee} OR "ClaimedBy" = {assignee} OR "CandidateUsers"::jsonb @> jsonb_build_array({assignee}::text)) AND "CandidateGroups"::jsonb @> jsonb_build_array({candidateGroup}::text)""");
        }
        if (assignee is not null)
        {
            return db.UserTasks.FromSqlInterpolated(
                $"""SELECT * FROM "UserTasks" WHERE "Assignee" = {assignee} OR "ClaimedBy" = {assignee} OR "CandidateUsers"::jsonb @> jsonb_build_array({assignee}::text)""");
        }
        if (candidateGroup is not null)
        {
            return db.UserTasks.FromSqlInterpolated(
                $"""SELECT * FROM "UserTasks" WHERE "CandidateGroups"::jsonb @> jsonb_build_array({candidateGroup}::text)""");
        }
        return db.UserTasks.AsQueryable();
    }
}
