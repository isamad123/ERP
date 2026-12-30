using System.Linq.Expressions;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.People;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>
/// The names on the rows of a report (R-533, R-600, R-601, R-607, R-608; one rule for the HR, the attendance and the leave reports since X3, R-3350): a name follows the field rules of
/// <c>hrm.persons</c> row by row, a name that is not shown is never found by typing it, the names shown unmasked are remembered for the access log, and a file says which of its columns are personal. One
/// instance per request: whoever answers a page calls <see cref="LogAsync"/>, a file hands <see cref="Shown"/> to the export engine.
/// </summary>
internal sealed class NamedRows(HrmDbContext db, IPermissionChecker permissions, IFieldAccess fields, IServiceProvider services)
{
    public const string FirstName = "first_name";
    public const string LastName = "last_name";

    /// <summary>The JSON names of the two in the file of a report (<c>IExportRowReader.PersonNames</c>).</summary>
    public static IReadOnlyCollection<string> Columns { get; } = ["firstName", "lastName"];

    private readonly Dictionary<Guid, FieldAccessMap> _maps = [];
    private bool? _readsPersons;

    /// <summary>The name fields this request has shown unmasked.</summary>
    public SortedSet<string> Shown { get; } = new(StringComparer.Ordinal);

    /// <summary>The rows that showed one.</summary>
    public int RowsShown { get; private set; }

    /// <summary>The class of a report column that holds a name; null for every other.</summary>
    public static string? ClassOf(string column) => column is FirstName or LastName ? "personal" : null;

    /// <summary>The most open access to a field of <c>hrm.persons</c> the caller has in the company (all companies when null): the upper bound of the per-row answers, for a file's list of columns.</summary>
    public async Task<FieldAccessLevel> FieldAsync(Guid? companyId, string field, CancellationToken cancellationToken)
    {
        if (PersonAccess.Fields.Find(field) is { IsName: true } && !await ReadsPersonsAsync(cancellationToken).ConfigureAwait(false))
        {
            return FieldAccessLevel.ReadOnly;
        }

        if (!_maps.TryGetValue(companyId ?? Guid.Empty, out var map))
        {
            map = await fields.ForAsync(PersonAccess.Fields, "read", companyId, cancellationToken).ConfigureAwait(false);
            _maps[companyId ?? Guid.Empty] = map;
        }

        return map.Of(field);
    }

    /// <summary>The access of a report's column in a file, as the export engine names it.</summary>
    public async Task<string> ColumnAccessAsync(Guid? companyId, string column, CancellationToken cancellationToken) =>
        ClassOf(column) is null ? "visible" : await FieldAsync(companyId, column, cancellationToken).ConfigureAwait(false) switch
        {
            FieldAccessLevel.Hidden => "hidden",
            FieldAccessLevel.Masked => "masked",
            _ => "visible",
        };

    /// <summary>
    /// Whether the caller reads person records at all. A name follows the field rules of the roles that read persons (R-533, R-601); a caller who reads no person record
    /// has no such rule: the report's own permission and scope decide, as before the names were classed (the engine would answer "hidden" for a resource the caller
    /// cannot read at all).
    /// </summary>
    private async Task<bool> ReadsPersonsAsync(CancellationToken ct) =>
        _readsPersons ??= await permissions.HasPermissionAsync(PeoplePermissions.PersonsRead, ct).ConfigureAwait(false);

    /// <summary>The rows whose both names the caller may read.</summary>
    public async Task<Expression<Func<T, bool>>> ReadableAsync<T>(CancellationToken cancellationToken)
        where T : class
    {
        var first = await WhereAsync<T>(FirstName, FieldAccessLevel.ReadOnly, cancellationToken).ConfigureAwait(false);
        var last = await WhereAsync<T>(LastName, FieldAccessLevel.ReadOnly, cancellationToken).ConfigureAwait(false);
        var row = first.Parameters[0];
        return Expression.Lambda<Func<T, bool>>(Expression.AndAlso(first.Body, new Rebind(last.Parameters[0], row).Visit(last.Body)!), row);
    }

    /// <summary>
    /// The report rows whose field of <c>hrm.persons</c> the caller reaches at <paramref name="level"/>, row by row (R-533 review H1, as R-534/R-611 does for the date of birth): the field plan of
    /// <c>hrm.persons</c> read over the rows, located by company, employment, unit and branch, so each row gets the most open level of the roles whose scope covers it. A manager's own employee role (scope
    /// own, no field rule) never reopens the names of the team.
    /// </summary>
    private async Task<Expression<Func<T, bool>>> WhereAsync<T>(string field, FieldAccessLevel level, CancellationToken ct)
        where T : class
    {
        if (!await ReadsPersonsAsync(ct).ConfigureAwait(false))
        {
            var row = Expression.Parameter(typeof(T), "row");
            return Expression.Lambda<Func<T, bool>>(Expression.Constant(true), row);
        }

        return (await fields.PlanAsync(PersonAccess.Fields, PersonsOf<T>(), "read", new DbContextScopeSource(db), ct).ConfigureAwait(false)).RowsWhere(field, level);
    }

    /// <summary>Where the person of a row is placed: the members of <see cref="INamedRow"/>, read as the row's own columns.</summary>
    private static ScopeTarget<T> PersonsOf<T>()
        where T : class
    {
        static Expression<Func<T, Guid?>> Of(string member)
        {
            var row = Expression.Parameter(typeof(T), "r");
            return Expression.Lambda<Func<T, Guid?>>(Expression.Convert(Expression.Property(row, member), typeof(Guid?)), row);
        }

        return new ScopeTarget<T>(PersonAccess.Fields.Resource, new Dictionary<ScopeDimension, Expression<Func<T, Guid?>>>
        {
            [ScopeDimension.Company] = Of(nameof(INamedRow.CompanyId)),
            [ScopeDimension.Employment] = Of(nameof(INamedRow.EmploymentId)),
            [ScopeDimension.OrgUnit] = Of(nameof(INamedRow.OrgUnitId)),
            [ScopeDimension.Branch] = Of(nameof(INamedRow.BranchId)),
        }, new Dictionary<string, Expression<Func<T, string?>>>());
    }

    /// <summary>
    /// Names follow the field rules of hrm.persons row by row (R-533, R-601; review H1): a hidden name is left empty, a masked one masked; the names shown unmasked are remembered for the access log. The
    /// scope clauses are sets of ids, so the plan's predicates are evaluated on the page in memory. Rows that name nobody are left alone.
    /// </summary>
    public async Task ShapeAsync<T>(IReadOnlyCollection<T> rows, CancellationToken cancellationToken)
        where T : class
    {
        if (rows.Count == 0 || !typeof(INamedRow).IsAssignableFrom(typeof(T)))
        {
            return;
        }

        var ct = cancellationToken;
        var firstRead = (await WhereAsync<T>(FirstName, FieldAccessLevel.ReadOnly, ct).ConfigureAwait(false)).Compile();
        var firstMasked = (await WhereAsync<T>(FirstName, FieldAccessLevel.Masked, ct).ConfigureAwait(false)).Compile();
        var lastRead = (await WhereAsync<T>(LastName, FieldAccessLevel.ReadOnly, ct).ConfigureAwait(false)).Compile();
        var lastMasked = (await WhereAsync<T>(LastName, FieldAccessLevel.Masked, ct).ConfigureAwait(false)).Compile();
        foreach (var row in rows)
        {
            var r = (INamedRow)row;
            var first = firstRead(row) ? FieldAccessLevel.ReadOnly : firstMasked(row) ? FieldAccessLevel.Masked : FieldAccessLevel.Hidden;
            var last = lastRead(row) ? FieldAccessLevel.ReadOnly : lastMasked(row) ? FieldAccessLevel.Masked : FieldAccessLevel.Hidden;
            r.FirstName = Shaped(r.FirstName, first) ?? string.Empty;
            r.LastName = Shaped(r.LastName, last);
            var shown = false;
            if (first >= FieldAccessLevel.ReadOnly && r.FirstName.Length > 0)
            {
                Shown.Add(FirstName);
                shown = true;
            }

            if (last >= FieldAccessLevel.ReadOnly && r.LastName is not null)
            {
                Shown.Add(LastName);
                shown = true;
            }

            RowsShown += shown ? 1 : 0;
        }

        static string? Shaped(string? value, FieldAccessLevel level) => level switch
        {
            FieldAccessLevel.Hidden => null,
            FieldAccessLevel.Masked => value is null ? null : FieldShaping.Mask(JsonValue.Create(value))?.GetValue<string>(),
            _ => value,
        };
    }

    /// <summary>
    /// The rows a search may answer: found by a number (the employee's, or the request's where the row has one), or rows whose both names the caller may read, so a hidden or masked name is never found by
    /// typing it. The report's own search still decides whether the text is in them.
    /// </summary>
    public async Task<IQueryable<T>> GuardSearchAsync<T>(IQueryable<T> rows, string? search, CancellationToken cancellationToken)
        where T : class
    {
        if (string.IsNullOrEmpty(search) || !typeof(INamedRow).IsAssignableFrom(typeof(T)) || !await ReadsPersonsAsync(cancellationToken).ConfigureAwait(false))
        {
            return rows;
        }

        var readable = await ReadableAsync<T>(cancellationToken).ConfigureAwait(false);
        var row = readable.Parameters[0];
        var pattern = Expression.Constant(ListSearch.Pattern(search));
        var body = readable.Body;
        foreach (var number in Numbers.Select(n => typeof(T).GetProperty(n)).OfType<System.Reflection.PropertyInfo>())
        {
            body = Expression.OrElse(Expression.Call(typeof(NpgsqlDbFunctionsExtensions), nameof(NpgsqlDbFunctionsExtensions.ILike), null, Expression.Constant(EF.Functions), Expression.Property(row, number), pattern), body);
        }

        return rows.Where(Expression.Lambda<Func<T, bool>>(body, row));
    }

    private static readonly string[] Numbers = ["EmployeeNo", "RequestNo"];

    /// <summary>One access-log row for the names a page showed unmasked, under the access log's name rule (R-600); none when it showed none.</summary>
    public async Task LogAsync(int rows, CancellationToken cancellationToken)
    {
        if (Shown.Count > 0)
        {
            await services.GetRequiredService<ISensitiveAccessLog>().RecordAsync(PersonAccess.Fields.Resource, null, [.. Shown], "view", rows, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class Rebind(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
