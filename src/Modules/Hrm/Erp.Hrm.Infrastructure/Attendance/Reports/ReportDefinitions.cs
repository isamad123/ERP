using System.Reflection;
using System.Text.Json.Serialization;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Reports;

/// <summary>What a report needs to run: the database, the data scope filter, its query roots and the rule for the names on its rows (X3, R-3350).</summary>
internal sealed record ReportContext(HrmDbContext Db, IDataScopeFilter Scope, IScopeQuerySource Source, Erp.Hrm.Infrastructure.Reports.NamedRows Names);

/// <summary>One page of a report: the rows, whether more follow, the number of rows in scope and the totals of the report.</summary>
internal sealed record ReportPage(IReadOnlyList<object> Rows, bool More, long Total, IReadOnlyDictionary<string, long>? Summary);

/// <summary>One standard attendance report: a view, how its rows are scoped, filtered and ordered, and its totals.</summary>
internal abstract class ReportDef(string code)
{
    public string Code { get; } = code;

    /// <summary>The columns of a row: the view's column name and the member name in the answer.</summary>
    public abstract IReadOnlyList<(string Key, string JsonName)> Columns { get; }

    public abstract Task<ReportPage> RunAsync(ReportContext context, ResolvedFilters filters, int skip, int take, bool summary, CancellationToken cancellationToken);
}

/// <summary>The second table of a report whose rows come from two (G35, R-3945): which rows are from it, how they are scoped, and the row's identifier.</summary>
internal sealed record SecondSource<T>(System.Linq.Expressions.Expression<Func<T, bool>> Of, ScopeTarget<T> Target, System.Linq.Expressions.Expression<Func<T, Guid>> Key)
    where T : class
{
    /// <summary>Rows of the second table that its own scope lets through, and rows of the first that the first's does.</summary>
    public System.Linq.Expressions.Expression<Func<T, bool>> Judged(IQueryable<Guid> first, IQueryable<Guid> second)
    {
        var row = Of.Parameters[0];
        var key = new ReplaceRow(Key.Parameters[0], row).Visit(Key.Body)!;
        System.Linq.Expressions.Expression In(IQueryable<Guid> ids) => System.Linq.Expressions.Expression.Call(typeof(Queryable), nameof(Queryable.Contains), [typeof(Guid)], ids.Expression, key);
        return System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(
            System.Linq.Expressions.Expression.OrElse(
                System.Linq.Expressions.Expression.AndAlso(Of.Body, In(second)),
                System.Linq.Expressions.Expression.AndAlso(System.Linq.Expressions.Expression.Not(Of.Body), In(first))), row);
    }

    private sealed class ReplaceRow(System.Linq.Expressions.ParameterExpression from, System.Linq.Expressions.ParameterExpression to) : System.Linq.Expressions.ExpressionVisitor
    {
        protected override System.Linq.Expressions.Expression VisitParameter(System.Linq.Expressions.ParameterExpression node) => node == from ? to : node;
    }
}

internal sealed class ReportDef<T>(
    string code,
    string sql,
    ScopeTarget<T> target,
    Func<IQueryable<T>, ResolvedFilters, IQueryable<T>> filter,
    Func<IQueryable<T>, IOrderedQueryable<T>> order,
    Func<IQueryable<T>, CancellationToken, Task<Dictionary<string, long>>> totals,
    Action<IReadOnlyList<T>, ResolvedFilters>? decorate = null,
    Func<ResolvedFilters, FormattableString>? ranged = null,
    SecondSource<T>? second = null) : ReportDef(code)
    where T : class
{
    public override IReadOnlyList<(string Key, string JsonName)> Columns { get; } =
    [
        .. typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .Select(p => (p.GetCustomAttribute<System.ComponentModel.DataAnnotations.Schema.ColumnAttribute>()?.Name ?? ToSnake(p.Name), char.ToLowerInvariant(p.Name[0]) + p.Name[1..])),
    ];

    public override async Task<ReportPage> RunAsync(ReportContext context, ResolvedFilters filters, int skip, int take, bool summary, CancellationToken cancellationToken)
    {
        // The view's text is a constant of this class (never built from input); the filters, scope and order are composed on top of it. A ranged report
        // reads a function of the view's rows for the asked days instead, the dates passed as parameters (S1.52, R-524: the day range must reach the
        // day table before the days are added up, so only those months' partitions are read).
        var all = (ranged is null ? context.Db.Database.SqlQueryRaw<T>(sql) : context.Db.Database.SqlQuery<T>(ranged(filters))).AsNoTracking();
        var scoped = await context.Scope.ApplyAsync(all, target, "read", context.Source, cancellationToken).ConfigureAwait(false);
        if (second is not null)
        {
            // Two tables in one report (G35, R-3945): each row by the reader's grant on the table it comes from, never one of them through a grant on the other.
            var first = scoped.Select(second.Key);
            var others = (await context.Scope.ApplyAsync(all, second.Target, "read", context.Source, cancellationToken).ConfigureAwait(false)).Select(second.Key);
            scoped = all.Where(second.Judged(first, others));
        }

        var filtered = await context.Names.GuardSearchAsync(filter(scoped, filters), filters.Search, cancellationToken).ConfigureAwait(false);
        var rows = await order(filtered).Skip(skip).Take(take + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        var more = rows.Count > take;
        if (more)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        decorate?.Invoke(rows, filters);
        await context.Names.ShapeAsync(rows, cancellationToken).ConfigureAwait(false);
        long total = 0;
        Dictionary<string, long>? sums = null;
        if (summary)
        {
            sums = await totals(filtered, cancellationToken).ConfigureAwait(false);
            if (sums.Remove(RowsKey, out var counted))
            {
                total = counted; // the totals query already counted the rows: one run of an expensive view less (R-318)
            }
            else
            {
                total = more || skip > 0 ? await filtered.LongCountAsync(cancellationToken).ConfigureAwait(false) : rows.Count;
            }
        }

        return new ReportPage([.. rows.Cast<object>()], more, total, sums);
    }

    /// <summary>
    /// The rows this report lists (its view or range function, the data scope, then its filters), with the data scope of <paramref name="resource"/> in place of the report's own (slice S1.69c,
    /// R-1390: the executive indicators read the very query of the list under the viewer's executive scope). Neither ordered nor paged.
    /// </summary>
    public async Task<IQueryable<T>> RowsAsync(ReportContext context, ResolvedFilters filters, string resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var all = (ranged is null ? context.Db.Database.SqlQueryRaw<T>(sql) : context.Db.Database.SqlQuery<T>(ranged(filters))).AsNoTracking();
        var other = new ScopeTarget<T>(resource, target.Locators, target.Attributes, target.Via);
        return filter(await context.Scope.ApplyAsync(all, other, "read", context.Source, cancellationToken).ConfigureAwait(false), filters);
    }

    /// <summary>A totals query may count the filtered rows under this key; it is the answer's <c>total</c>, not a summary figure.</summary>
    public const string RowsKey = "_rows";

    private static string ToSnake(string name) => string.Concat(name.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
}
