namespace Fleans.Application.QueryModels;

/// <param name="IsTotalCountCapped">
/// True when the query stopped counting at a limit: there are at least <paramref name="TotalCount"/>
/// matching items, possibly more. Lists that can grow without bound (instances, #1223) cap the count
/// so a page does not scan the whole filtered set.
/// </param>
public record PagedResult<T>(
    IReadOnlyList<T> Items,
    int TotalCount,
    int Page,
    int PageSize,
    bool IsTotalCountCapped = false);
