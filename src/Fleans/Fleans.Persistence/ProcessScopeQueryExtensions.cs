using System.Linq.Expressions;
using Fleans.Application;

namespace Fleans.Persistence;

/// <summary>The one place a <see cref="ProcessScope"/> becomes a SQL predicate (#1269).</summary>
internal static class ProcessScopeQueryExtensions
{
    /// <summary>
    /// The rows whose process definition key is in <paramref name="scope"/>; <paramref name="query"/>
    /// unchanged for <see cref="ProcessScope.All"/>.
    /// </summary>
    public static IQueryable<T> InScope<T>(
        this IQueryable<T> query, ProcessScope scope, Expression<Func<T, string>> keyOf)
    {
        if (scope.IsAll)
            return query;
        if (scope.IsNone)
            return query.Where(_ => false);

        // Each lambda captures its value, so EF sends it as a parameter and caches one plan per shape.
        var tests = new List<Expression<Func<string, bool>>>();
        if (scope.Keys is [var single])
            tests.Add(key => key == single);
        else if (scope.Keys is { Count: > 1 } keys)
            tests.Add(key => keys.Contains(key));
        // Not StartsWith: EF turns it into LIKE, which ignores ASCII case on SQLite, so "orders-*" would
        // also open "Orders-1". ProcessScope.Contains compares ordinally, and so must this.
        foreach (var prefix in scope.Prefixes)
            tests.Add(key => key.Substring(0, prefix.Length) == prefix);

        var any = tests
            .Select(test => new ReplaceParameter(test.Parameters[0], keyOf.Body).Visit(test.Body))
            .Aggregate(Expression.OrElse);
        return query.Where(Expression.Lambda<Func<T, bool>>(any, keyOf.Parameters));
    }

    private sealed class ReplaceParameter(ParameterExpression parameter, Expression replacement) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) =>
            node == parameter ? replacement : base.VisitParameter(node);
    }
}
