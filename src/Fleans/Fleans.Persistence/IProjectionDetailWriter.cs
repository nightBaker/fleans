using Fleans.Domain.Events;

namespace Fleans.Persistence;

/// <summary>Optional provider fast path for the details of first completions.</summary>
public interface IProjectionDetailWriter
{
    /// <summary>
    /// Insert all three detail sets inside the caller's transaction. Return false on
    /// a conflict to roll back the batch and retry via the tracked diff. Other errors propagate.
    /// </summary>
    Task<bool> TryInsertAsync(FleanCommandDbContext db, IReadOnlyList<(Guid Id, ProjectionWrite Write)> batch);
}
