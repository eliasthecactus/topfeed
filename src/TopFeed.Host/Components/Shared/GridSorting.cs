using System.Linq.Expressions;
using Microsoft.FluentUI.AspNetCore.Components;

namespace TopFeed.Host.Components.Shared;

/// <summary>Sorting for grids that load their rows page by page from the database.</summary>
public static class GridSorting
{
    /// <summary>
    /// Placeholder that only switches on the sort button in the column header. The rows come from an items provider,
    /// which sorts in the database with <see cref="ApplySort{T,TRow}"/>.
    /// </summary>
    public static GridSort<T> Server<T>() => Holder<T>.Instance;

    private static class Holder<T> { public static readonly GridSort<T> Instance = GridSort<T>.ByAscending(_ => 0); }

    /// <summary>Orders by the column the user picked (matched by column title). Null when no listed column is sorted.</summary>
    public static IOrderedQueryable<T>? ApplySort<T, TRow>(this IQueryable<T> q, GridItemsProviderRequest<TRow> req,
        params (string Title, Expression<Func<T, object?>> Key)[] columns)
    {
        var sort = req.SortColumns.FirstOrDefault();
        if (sort?.Column.Title is not { } title) return null;
        var key = columns.FirstOrDefault(c => c.Title == title).Key;
        if (key is null) return null;
        return sort.Ascending ? q.OrderBy(key) : q.OrderByDescending(key);
    }
}
