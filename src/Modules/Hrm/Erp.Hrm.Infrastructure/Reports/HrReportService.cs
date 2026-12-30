using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Documents;
using Erp.Hrm.Contracts.People;
using Erp.Hrm.Contracts.Reports;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance.Reports;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>
/// The standard HR reports (slice S1.51a; FR-HRM-RPT-02, RPT-04, GHR-03, GHR-06). Each report reads one read-only database view (<c>hrm.rpt_hr_*</c>, HR tables only) and applies here, in this order:
/// the data scope of the caller's read grant on the table behind the report (exactly as the generated lists do), the filters, the personal-field rule (a date of birth the caller may not read is blank, and a
/// birthday row is not listed at all), and the names of units, branches and locations (kernel records, batched per page). The permission <c>hrm.reports.hr.read</c> opens the reports. No view or row type has a pay
/// or salary member. The export engine reads the same pages as the person who asked through <see cref="ReadRowsAsync"/>.
/// </summary>
internal sealed partial class HrReportService(
    HrmDbContext db,
    IClock clock,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    IOrgStructure org,
    EmploymentApplier applier,
    VaultAccess vault,
    ReportCatalogue catalogue,
    IServiceProvider services) : IHrReportService, IHrDashboardService
{
    public const string UnknownGroup = "errors.hrm.report.group_unknown";
    public const string RangeOrder = "errors.hrm.report.range_order";
    public const string RangeTooLong = "errors.hrm.report.range_too_long";
    public const string DaysOutOfRange = "errors.hrm.report.days_out_of_range";
    public const string AgeOrder = "errors.hrm.report.age_order";
    public const string AgeNotPermitted = "errors.hrm.report.age_not_permitted";
    public const int MostRows = 500;
    public const int DefaultRows = 100;
    public const int MostDays = 366;

    /// <summary>The movements of every reader: an exit stands on the last working day (R-3943), in the list, on the dashboards and in the attrition alike.</summary>
    private const string MovementsSql = "select * from hrm.rpt_hr_movement_days";
    private const int DefaultMovementDays = 30;
    private const int DefaultCelebrationDays = 30;
    private const int DefaultExpiryDays = 60;
    private const int MostDocumentRows = 20000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    private static readonly string[] Groupings = [HrReportKinds.ByUnit, HrReportKinds.ByGrade, HrReportKinds.ByLocation, HrReportKinds.ByBranch];

    private DbContextScopeSource Source => new(db);

    private static readonly Dictionary<string, (Type Row, string? Permission)> Reports = new()
    {
        [HrReportCodes.EmployeeMaster] = (typeof(EmployeeRow), null),
        [HrReportCodes.Strength] = (typeof(StrengthRow), null),
        [HrReportCodes.Movements] = (typeof(MovementRow), null),
        [HrReportCodes.Celebrations] = (typeof(CelebrationRow), null),
        [HrReportCodes.DocumentExpiry] = (typeof(DocumentExpiryRow), VaultPermissions.Read),
        [HrReportCodes.Expiries] = (typeof(ExpiryRow), null),
    };

    public IReadOnlyList<(string Key, string JsonName, string? FieldClass)>? ColumnsOf(string code) =>
        Reports.TryGetValue(code, out var r) ? Columns(r.Row) : null;

    private static List<(string Key, string JsonName, string? FieldClass)> Columns(Type row) =>
    [
        .. row.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .Select(p =>
            {
                var key = ColumnOf(p);
                return (key, char.ToLowerInvariant(p.Name[0]) + p.Name[1..], key is "date_of_birth" or "first_name" or "last_name" ? "personal" : JobFieldOf(key) is { } job ? JobClass(job) : null);
            }),
    ];

    private static string ToSnake(string name) => string.Concat(name.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    public async Task<PeopleResult> CatalogueAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(HrReportPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var allowed = new List<ReportCatalogueEntry>();
        var held = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var entry in catalogue.Entries)
        {
            if (!held.TryGetValue(entry.Permission, out var yes))
            {
                yes = await permissions.HasPermissionAsync(entry.Permission, cancellationToken).ConfigureAwait(false);
                held[entry.Permission] = yes;
            }

            if (yes && (entry.Code != "hr." + HrReportCodes.DocumentExpiry || await ReadsPapersOfOthersAsync(cancellationToken).ConfigureAwait(false)))
            {
                allowed.Add(entry);
            }
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            entries = allowed.Select(e => new
            {
                code = e.Code, module = e.Module, kind = e.Kind, nameKey = e.NameKey, descriptionKey = e.DescriptionKey, permission = e.Permission, api = e.Api, source = e.Source,
                filters = e.Filters, exportType = e.ExportType, exportFormats = e.ExportFormats, requirement = e.Requirement, slice = e.Slice, listedBy = e.ListedBy, needs = e.Needs,
                columns = Reports.TryGetValue(e.Code.StartsWith("hr.", StringComparison.Ordinal) ? e.Code[3..] : string.Empty, out var r) ? Columns(r.Row).Select(c => c.JsonName).ToList() : null,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> RunAsync(string code, HrReportQuery query, int? limit, int? offset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await MayRunAsync(code, cancellationToken).ConfigureAwait(false))
        {
            return Reports.ContainsKey(code) ? PeopleResult.Forbidden() : PeopleResult.NotFound;
        }

        var resolved = await ResolveAsync(code, query, cancellationToken).ConfigureAwait(false);
        if (resolved.Error is { } error)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [error.Field] = [error.Key] });
        }

        var take = Math.Clamp(limit ?? DefaultRows, 1, MostRows);
        var skip = Math.Max(0, offset ?? 0);
        var page = await PageAsync(code, resolved.Value!, skip, take, summary: true, cancellationToken).ConfigureAwait(false);
        await LogShownAsync(page.Rows.Count, page.Rows, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            code,
            asOf = resolved.Value!.AsOf,
            from = resolved.Value.Base.From,
            to = resolved.Value.Base.To,
            items = page.Rows,
            more = page.More,
            next = page.More ? skip + take : (int?)null,
            total = page.Total,
            summary = page.Summary,
        });
    }

    public async Task<(IReadOnlyList<JsonObject> Rows, int? Next, IReadOnlyList<string> Shown)?> ReadRowsAsync(string code, HrReportQuery query, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await MayRunAsync(code, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var resolved = await ResolveAsync(code, query, cancellationToken).ConfigureAwait(false);
        if (resolved.Value is null)
        {
            return null;
        }

        var take = Math.Clamp(limit, 1, MostRows);
        var page = await PageAsync(code, resolved.Value, Math.Max(0, offset), take, summary: false, cancellationToken).ConfigureAwait(false);
        var shown = new SortedSet<string>(_namesShown, StringComparer.Ordinal);
        if (page.Rows.OfType<EmployeeRow>().Any(r => r.DateOfBirth is not null))
        {
            shown.Add("date_of_birth");
        }

        shown.UnionWith(_jobShown.SelectMany(f => JobColumns[f]));
        return (page.Rows.Select(r => (JsonObject)JsonSerializer.SerializeToNode(r, Json)!).ToList(), page.More ? offset + take : null, [.. shown]);
    }

    public async Task<bool> CanReadBirthDateAsync(Guid? companyId, CancellationToken cancellationToken) =>
        await PersonFieldAsync(companyId, "date_of_birth", cancellationToken).ConfigureAwait(false) >= FieldAccessLevel.ReadOnly;

    /// <summary>
    /// The most open access to a field of <c>hrm.persons</c> the caller has in the company (all companies when null): the upper bound of the per-row answers, used for
    /// the export's column list (its rows are shaped row by row before the engine sees them, R-533 review H1) and for the date of birth.
    /// </summary>
    public async Task<FieldAccessLevel> PersonFieldAsync(Guid? companyId, string field, CancellationToken cancellationToken)
    {
        if (PersonAccess.Fields.Find(field) is { IsName: true } && !await ReadsPersonsAsync(cancellationToken).ConfigureAwait(false))
        {
            return FieldAccessLevel.ReadOnly;
        }

        if (!_personMaps.TryGetValue(companyId ?? Guid.Empty, out var map))
        {
            map = await fields.ForAsync(PersonAccess.Fields, "read", companyId, cancellationToken).ConfigureAwait(false);
            _personMaps[companyId ?? Guid.Empty] = map;
        }

        return map.Of(field);
    }

    // R-533 (R-601): the field maps of hrm.persons by company (one per company and request), the name fields this request has shown unmasked and the rows shown.
    private readonly Dictionary<Guid, FieldAccessMap> _personMaps = [];
    private readonly SortedSet<string> _namesShown = new(StringComparer.Ordinal);
    private bool? _readsPersons;
    private int _namedRowsShown;

    /// <summary>
    /// Whether the caller reads person records at all. A name follows the field rules of the roles that read persons (R-533, R-601); a caller who reads no person record
    /// has no such rule: the report's own permission and scope decide, as before the names were classed (the engine would answer "hidden" for a resource the caller
    /// cannot read at all).
    /// </summary>
    private async Task<bool> ReadsPersonsAsync(CancellationToken ct) =>
        _readsPersons ??= await permissions.HasPermissionAsync(PeoplePermissions.PersonsRead, ct).ConfigureAwait(false);

    /// <summary>
    /// The report rows whose <paramref name="field"/> of <c>hrm.persons</c> the caller reaches at <paramref name="level"/>, row by row (R-533 review H1, as R-534/R-611
    /// does for the date of birth): the field plan of <c>hrm.persons</c> read over the rows, located by company, employment, unit and branch, so each row gets the most
    /// open level of the roles whose scope covers it. A manager's own employee role (scope own, no field rule) never reopens the names of the team.
    /// </summary>
    private async Task<Expression<Func<T, bool>>> PersonFieldWhereAsync<T>(ScopeTarget<T> persons, string field, FieldAccessLevel level, CancellationToken ct)
        where T : class
    {
        if (!await ReadsPersonsAsync(ct).ConfigureAwait(false))
        {
            var row = Expression.Parameter(typeof(T), "row");
            return Expression.Lambda<Func<T, bool>>(Expression.Constant(true), row);
        }

        return (await fields.PlanAsync(PersonAccess.Fields, persons, "read", Source, ct).ConfigureAwait(false)).RowsWhere(field, level);
    }

    private static ScopeTarget<T> PersonsOf<T>()
        where T : class, INamedRow =>
        Target<T>(PersonAccess.Fields.Resource, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId);

    /// <summary>
    /// Names follow the field rules of hrm.persons row by row (R-533, R-601; review H1): a hidden name is left empty, a masked one masked; the names shown unmasked
    /// are remembered for the access log. The scope clauses are sets of ids, so the plan's predicates are evaluated on the page in memory.
    /// </summary>
    private async Task ShapeNamesAsync<T>(IReadOnlyCollection<T> rows, CancellationToken ct)
        where T : class, INamedRow
    {
        if (rows.Count == 0)
        {
            return;
        }

        var persons = PersonsOf<T>();
        var firstRead = (await PersonFieldWhereAsync(persons, "first_name", FieldAccessLevel.ReadOnly, ct).ConfigureAwait(false)).Compile();
        var firstMasked = (await PersonFieldWhereAsync(persons, "first_name", FieldAccessLevel.Masked, ct).ConfigureAwait(false)).Compile();
        var lastRead = (await PersonFieldWhereAsync(persons, "last_name", FieldAccessLevel.ReadOnly, ct).ConfigureAwait(false)).Compile();
        var lastMasked = (await PersonFieldWhereAsync(persons, "last_name", FieldAccessLevel.Masked, ct).ConfigureAwait(false)).Compile();
        var shownRows = 0;
        foreach (var r in rows)
        {
            var first = firstRead(r) ? FieldAccessLevel.ReadOnly : firstMasked(r) ? FieldAccessLevel.Masked : FieldAccessLevel.Hidden;
            var last = lastRead(r) ? FieldAccessLevel.ReadOnly : lastMasked(r) ? FieldAccessLevel.Masked : FieldAccessLevel.Hidden;
            r.FirstName = Shaped(r.FirstName, first) ?? string.Empty;
            r.LastName = Shaped(r.LastName, last);
            var shown = false;
            if (first >= FieldAccessLevel.ReadOnly && r.FirstName.Length > 0)
            {
                _namesShown.Add("first_name");
                shown = true;
            }

            if (last >= FieldAccessLevel.ReadOnly && r.LastName is not null)
            {
                _namesShown.Add("last_name");
                shown = true;
            }

            shownRows += shown ? 1 : 0;
        }

        _namedRowsShown += shownRows;

        static string? Shaped(string? value, FieldAccessLevel level) => level switch
        {
            FieldAccessLevel.Hidden => null,
            FieldAccessLevel.Masked => value is null ? null : FieldShaping.Mask(JsonValue.Create(value))?.GetValue<string>(),
            _ => value,
        };
    }

    /// <summary>
    /// A search by employee number, or by name on the rows whose both names the caller may read (R-533; review H1: judged row by row, so a hidden or masked name is
    /// never found by typing it, whatever the caller's other roles open on other rows).
    /// </summary>
    private async Task<Expression<Func<T, bool>>?> SearchAsync<T>(string? text, Expression<Func<T, string, bool>> byNumber, Expression<Func<T, string, bool>> byName, CancellationToken ct)
        where T : class, INamedRow
    {
        if (Search(text, byNumber) is not { } number)
        {
            return null;
        }

        var persons = PersonsOf<T>();
        var first = await PersonFieldWhereAsync(persons, "first_name", FieldAccessLevel.ReadOnly, ct).ConfigureAwait(false);
        var last = await PersonFieldWhereAsync(persons, "last_name", FieldAccessLevel.ReadOnly, ct).ConfigureAwait(false);
        var name = Search(text, byName)!;
        var row = number.Parameters[0];
        Expression On(LambdaExpression l) => new ReplaceParameter(l.Parameters[0], row).Visit(l.Body)!;
        return Expression.Lambda<Func<T, bool>>(Expression.OrElse(number.Body, Expression.AndAlso(Expression.AndAlso(On(first), On(last)), On(name))), row);
    }

    /// <summary>
    /// One access-log row for the names a report page showed unmasked, under the access log's name rule (R-600). A page that also shows a date of birth is not a name-only
    /// list: the date of birth is listed with the names and the row is written every time (review M2a).
    /// </summary>
    private async Task LogShownAsync(int rows, IReadOnlyCollection<object>? page, CancellationToken ct)
    {
        var shown = new SortedSet<string>(_namesShown, StringComparer.Ordinal);
        if (page is not null && page.OfType<EmployeeRow>().Any(r => r.DateOfBirth is not null))
        {
            shown.Add("date_of_birth");
        }

        if (shown.Count > 0)
        {
            await services.GetRequiredService<ISensitiveAccessLog>().RecordAsync(PersonAccess.Fields.Resource, null, [.. shown], "view", rows, ct).ConfigureAwait(false);
        }

        if (_jobShown.Count > 0)
        {
            await services.GetRequiredService<ISensitiveAccessLog>().RecordAsync(EmploymentAssignmentAccess.Fields.Resource, null, [.. _jobShown], "view", rows, ct).ConfigureAwait(false); // R-3197
        }
    }

    private async Task<bool> MayRunAsync(string code, CancellationToken ct)
    {
        if (!Reports.TryGetValue(code, out var report) || !await permissions.HasPermissionAsync(HrReportPermissions.Read, ct).ConfigureAwait(false))
        {
            return false;
        }

        return report.Permission is null || (await permissions.HasPermissionAsync(report.Permission, ct).ConfigureAwait(false) && await ReadsPapersOfOthersAsync(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Whether the caller may read papers in the vault beyond their own (R-3264, gap B65). Without that the report of expiring papers is not offered and not run: a manager who is also an
    /// employee would otherwise see only their own papers under the title of the team's.
    /// </summary>
    private async Task<bool> ReadsPapersOfOthersAsync(CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(VaultPermissions.Read, ct).ConfigureAwait(false))
        {
            return false;
        }

        var user = services.GetRequiredService<ICurrentActor>().UserId;
        var people = await scope.ApplyAsync(db.Set<Employment>().AsNoTracking(), new ScopeTarget<Employment>(EmployeeDocumentAccess.Scope.Resource, EmploymentAccess.Scope.Locators, EmploymentAccess.Scope.Attributes), "read", Source, ct).ConfigureAwait(false);
        return await people.AnyAsync(e => e.UserRef != user, ct).ConfigureAwait(false) || !await people.AnyAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The query with its defaults: the company's date, the as-of date, the date range (at most a year) and the window of days.</summary>
    private async Task<(HrFilters? Value, (string Field, string Key)? Error)> ResolveAsync(string code, HrReportQuery q, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var today = q.CompanyId is { } company ? await applier.TodayAsync(company, now, ct).ConfigureAwait(false) : DateOnly.FromDateTime(now.UtcDateTime);
        if (q.From is { } from && q.To is { } to)
        {
            if (to < from)
            {
                return (null, ("to", RangeOrder));
            }

            if (to.DayNumber - from.DayNumber + 1 > 3 * 366)
            {
                return (null, ("to", RangeTooLong));
            }
        }

        if (q.Days is { } days && (days < 1 || days > MostDays))
        {
            return (null, ("days", DaysOutOfRange));
        }

        var group = string.IsNullOrWhiteSpace(q.GroupBy) ? HrReportKinds.ByUnit : q.GroupBy!.Trim();
        if (code == HrReportCodes.Strength && !Groupings.Contains(group))
        {
            return (null, ("groupBy", UnknownGroup));
        }

        if (q.AgeFrom is < 0 || q.AgeTo is < 0 || (q.AgeFrom is { } af && q.AgeTo is { } at && at < af))
        {
            return (null, ("ageTo", AgeOrder));
        }

        var basis = new ResolvedFilters(q.CompanyId, q.From, q.To, today, q.UnitId, q.BranchId, q.LocationId, q.EmploymentId, q.Search?.Trim(), q.Status, q.Kind, null)
        {
            Units = await ReportQueryExtensions.UnitsAsync(org, q.UnitId, today, ct).ConfigureAwait(false),
        };
        var resolved = new HrFilters(basis, q.AsOf ?? today, q.Days, q.GradeId, group, string.IsNullOrWhiteSpace(q.Gender) ? null : q.Gender.Trim(), q.AgeFrom, q.AgeTo);

        // An age is a date of birth in disguise: a caller may filter by it only where every person in view has a date of birth the role may read (GHR-06). Every report
        // that takes the filter is checked, not only the employee master: the strength report counts the same rows, so a head count by age would give a date of birth away
        // (R-534 re-review N1).
        if ((q.AgeFrom is not null || q.AgeTo is not null)
            && !await BirthDatesReadableAsync(resolved, ct).ConfigureAwait(false))
        {
            return (null, (q.AgeFrom is not null ? "ageFrom" : "ageTo", AgeNotPermitted));
        }

        return (resolved, null);
    }

    private async Task<ReportPage> PageAsync(string code, HrFilters f, int skip, int take, bool summary, CancellationToken ct) => code switch
    {
        HrReportCodes.EmployeeMaster => await EmployeeMasterAsync(f, skip, take, summary, ct).ConfigureAwait(false),
        HrReportCodes.Strength => await StrengthAsync(f, skip, take, ct).ConfigureAwait(false),
        HrReportCodes.Movements => await MovementsAsync(f, skip, take, summary, ct).ConfigureAwait(false),
        HrReportCodes.Celebrations => await CelebrationsAsync(f, skip, take, summary, ct).ConfigureAwait(false),
        HrReportCodes.Expiries => await ExpiriesAsync(f, skip, take, summary, ct).ConfigureAwait(false),
        _ => await DocumentExpiryAsync(f, skip, take, summary, ct).ConfigureAwait(false),
    };

    // ---- the reports ----

    /// <summary>The employee rows in the caller's scope: of the read grant on <c>hrm.employments</c>, or (S1.69c) of another resource's grant, the executive scope.</summary>
    private async Task<IQueryable<EmployeeRow>> ScopedEmployeesAsync(CancellationToken ct, string resource = "hrm.employments")
    {
        var all = db.Database.SqlQueryRaw<EmployeeRow>("select * from hrm.rpt_hr_employees").AsNoTracking();
        return await scope.ApplyAsync(all, Target<EmployeeRow>(resource, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), "read", Source, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the caller may read the date of birth of every employee in view (never a partial answer). Decided row by row (R-534, R-611): each row is judged
    /// by the roles whose <c>hrm.persons</c> read scope covers it, so a manager's own employee role (scope own) never opens the team's dates of birth.
    /// </summary>
    private async Task<bool> BirthDatesReadableAsync(HrFilters f, CancellationToken ct)
    {
        var scoped = await ScopedEmployeesAsync(ct).ConfigureAwait(false);
        var readable = await BirthDateReadableAsync(Target<EmployeeRow>(PersonAccess.Fields.Resource, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), ct).ConfigureAwait(false);
        var unreadable = Expression.Lambda<Func<EmployeeRow, bool>>(Expression.Not(readable.Body), readable.Parameters);
        return !await scoped.Place(f.Base, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId, r => r.LocationId).Where(unreadable).AnyAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The rows whose date of birth the caller may read, as a predicate the database applies (R-534, R-611): the field plan of <c>hrm.persons</c> read over the
    /// report rows, located by their employment, so each row gets the level of the roles whose scope covers it (<see cref="FieldAccessPlans.RowsWhere{T}"/>). A row the caller sees through employments but no
    /// persons right covers is not readable (S1.84a, R-2285; R-614 N2): the employee role, which covers one's own record, never answers for somebody else's.
    /// </summary>
    private async Task<Expression<Func<T, bool>>> BirthDateReadableAsync<T>(ScopeTarget<T> target, CancellationToken ct)
        where T : class =>
        (await fields.PlanAsync(PersonAccess.Fields, target, "read", Source, ct).ConfigureAwait(false)).RowsWhere("date_of_birth", FieldAccessLevel.ReadOnly, coveredOnly: true);

    private async Task<IQueryable<EmployeeRow>> EmployeesAsync(HrFilters f, CancellationToken ct, string resource = "hrm.employments")
    {
        var b = f.Base;
        var asOf = f.AsOf;
        var scoped = await ScopedEmployeesAsync(ct, resource).ConfigureAwait(false);

        // An age filter matches only rows whose date of birth the caller may read (R-534 N1): ResolveAsync refuses the filter when any row in view is unreadable, and this keeps
        // any other path to the age filter from counting a hidden date of birth.
        var ageReadable = f.AgeFrom is not null || f.AgeTo is not null
            ? await BirthDateReadableAsync(Target<EmployeeRow>(PersonAccess.Fields.Resource, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), ct).ConfigureAwait(false)
            : null;

        // As of a day: employed that day (joined, not yet left) and the assignment span in force that day (GHR-03). The status is today's status.
        var q = scoped.Where(r => r.JoiningDate <= asOf && (r.SeparationDate == null || r.SeparationDate >= asOf) && r.AssignedFrom <= asOf && (r.AssignedTo == null || r.AssignedTo > asOf))
            .Place(b, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId, r => r.LocationId)
            .Maybe(f.GradeId is { } g ? (Expression<Func<EmployeeRow, bool>>)(r => r.GradeId == g) : null)
            .Maybe(f.GradeId is null ? null : await GradeReadableAsync(ct).ConfigureAwait(false)) // R-3197: a filter does not find through a grade the caller may not read
            .Maybe(b.Status is { Length: > 0 } s ? (Expression<Func<EmployeeRow, bool>>)(r => r.Status == s) : null)
            .Maybe(b.Kind is { Length: > 0 } k ? (Expression<Func<EmployeeRow, bool>>)(r => r.EmployeeType == k) : null)
            .Maybe(f.Gender is { } gender ? (Expression<Func<EmployeeRow, bool>>)(r => r.Gender == gender) : null)
            .Maybe(f.AgeFrom is { } ageFrom ? (Expression<Func<EmployeeRow, bool>>)(r => r.DateOfBirth != null && r.DateOfBirth <= DashboardRules.BornOnOrBefore(asOf, ageFrom)) : null)
            .Maybe(f.AgeTo is { } ageTo ? (Expression<Func<EmployeeRow, bool>>)(r => r.DateOfBirth != null && r.DateOfBirth >= DashboardRules.BornOnOrAfter(asOf, ageTo)) : null)
            .Maybe(ageReadable)
            .Maybe(await SearchAsync<EmployeeRow>(b.Search, (r, t) => EF.Functions.ILike(r.EmployeeNo, t), (r, t) => EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(r.FirstName + " " + (r.LastName ?? string.Empty)), t), ct).ConfigureAwait(false));
        return q;
    }

    private async Task<ReportPage> EmployeeMasterAsync(HrFilters f, int skip, int take, bool summary, CancellationToken ct)
    {
        var q = await EmployeesAsync(f, ct).ConfigureAwait(false);
        var rows = await q.OrderBy(r => r.EmployeeNo).ThenBy(r => r.EmploymentId).Skip(skip).Take(take + 1).ToListAsync(ct).ConfigureAwait(false);
        var more = rows.Count > take;
        if (more)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        await NamesAsync(rows, ct).ConfigureAwait(false);
        await ShapeNamesAsync(rows, ct).ConfigureAwait(false);
        await BlankBirthDatesAsync(rows, ct).ConfigureAwait(false);
        await ShapeJobAsync(rows, ct).ConfigureAwait(false);
        long total = 0;
        Dictionary<string, long>? sums = null;
        if (summary)
        {
            var byType = await q.GroupBy(r => r.EmployeeType).Select(g => new { g.Key, N = g.LongCount() }).ToListAsync(ct).ConfigureAwait(false);
            sums = byType.ToDictionary(x => "type." + x.Key, x => x.N);
            total = byType.Sum(x => x.N);
        }

        return new ReportPage([.. rows.Cast<object>()], more, total, sums);
    }

    private async Task<ReportPage> StrengthAsync(HrFilters f, int skip, int take, CancellationToken ct)
    {
        var q = await EmployeesAsync(f, ct).ConfigureAwait(false);
        if (f.GroupBy == HrReportKinds.ByGrade)
        {
            q = q.Maybe(await GradeReadableAsync(ct).ConfigureAwait(false));
        }

        Expression<Func<EmployeeRow, Guid?>> key = f.GroupBy switch
        {
            HrReportKinds.ByGrade => r => r.GradeId,
            HrReportKinds.ByLocation => r => r.LocationId,
            HrReportKinds.ByBranch => r => r.BranchId,
            _ => r => r.OrgUnitId,
        };
        var groups = await q.GroupBy(key).Select(g => new
        {
            Id = g.Key, N = g.LongCount(), Male = g.LongCount(x => x.Gender == "male"), Female = g.LongCount(x => x.Gender == "female"),
            Code = g.Max(x => x.GradeCode), Name = g.Max(x => x.GradeName),
        }).ToListAsync(ct).ConfigureAwait(false);
        var rows = groups.Select(g => new StrengthRow
        {
            GroupBy = f.GroupBy, GroupId = g.Id, Code = f.GroupBy == HrReportKinds.ByGrade ? g.Code : null, Name = f.GroupBy == HrReportKinds.ByGrade ? g.Name : null,
            Headcount = g.N, Male = g.Male, Female = g.Female, Other = g.N - g.Male - g.Female,
        }).ToList();
        await NamesAsync(rows, ct).ConfigureAwait(false);
        var ordered = rows.OrderBy(r => r.Name ?? r.Code ?? "￿", StringComparer.Ordinal).ThenBy(r => r.GroupId).ToList();
        var page = ordered.Skip(skip).Take(take).ToList();
        var sums = new Dictionary<string, long> { ["headcount"] = rows.Sum(r => r.Headcount), ["male"] = rows.Sum(r => r.Male), ["female"] = rows.Sum(r => r.Female), ["other"] = rows.Sum(r => r.Other) };
        return new ReportPage([.. page.Cast<object>()], skip + take < ordered.Count, ordered.Count, sums);
    }

    /// <summary>
    /// The movements in view for a period (the report and the joiners and leavers tiles share it, so a tile equals its list): those of the people the caller may read, as in the
    /// other people reports (R-3264, gap B65: a manager may read the team but not the employment events, and the report said that nobody had joined), and the leaving of whoever
    /// reported to the caller on their last day, who belongs to no team any more. <paramref name="resource"/> is another reader's own scope (the executive workspace).
    /// </summary>
    private async Task<IQueryable<MovementRow>> MovementsQueryAsync(HrFilters f, DateOnly from, DateOnly to, CancellationToken ct, string? resource = null)
    {
        var b = f.Base;
        var all = db.Database.SqlQueryRaw<MovementRow>(MovementsSql).AsNoTracking();
        var scoped = await scope.ApplyAsync(all, Target<MovementRow>(resource ?? "hrm.employments", r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), "read", Source, ct).ConfigureAwait(false);
        if (resource is null)
        {
            var user = services.GetRequiredService<ICurrentActor>().UserId;
            var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user).Select(e => new { e.Id, e.CompanyId }).ToListAsync(ct).ConfigureAwait(false);
            var companies = new List<Guid>();
            foreach (var company in mine.Select(m => m.CompanyId).Distinct())
            {
                if (await services.GetRequiredService<ICallerAccess>().CoversCompanyAsync(HrReportPermissions.Read, company, ct).ConfigureAwait(false))
                {
                    companies.Add(company);
                }
            }

            var managing = mine.Select(m => (Guid?)m.Id).ToList();
            if (companies.Count > 0)
            {
                // The job details end on the day a separation takes effect, the day after the last working day the row shows, so the span that ends that day names the last manager.
                var left = db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.ValidTo != null && managing.Contains(a.ManagerEmploymentId)).Select(a => new { a.EmploymentId, Day = a.ValidTo!.Value });
                var inScope = scoped.Select(r => r.EventId);
                scoped = all.Where(r => inScope.Contains(r.EventId)
                    || (r.Movement == HrReportKinds.Exit && companies.Contains(r.CompanyId) && left.Any(a => a.EmploymentId == r.EmploymentId && a.Day == r.EffectiveDate.AddDays(1))));
            }
        }

        return scoped.Between(r => r.EffectiveDate, from, to)
            .Place(b, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId, r => r.LocationId)
            .Maybe(b.Kind is { Length: > 0 } k ? (Expression<Func<MovementRow, bool>>)(r => r.Movement == k) : null)
            .Maybe(await SearchAsync<MovementRow>(b.Search, (r, t) => EF.Functions.ILike(r.EmployeeNo, t), (r, t) => EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(r.FirstName + " " + (r.LastName ?? string.Empty)), t), ct).ConfigureAwait(false));
    }

    private async Task<ReportPage> MovementsAsync(HrFilters f, int skip, int take, bool summary, CancellationToken ct)
    {
        var b = f.Base;
        var to = b.To ?? b.Today;
        var from = b.From ?? to.AddDays(-DefaultMovementDays);
        var q = await MovementsQueryAsync(f, from, to, ct).ConfigureAwait(false);
        var rows = await q.OrderBy(r => r.EffectiveDate).ThenBy(r => r.EmployeeNo).ThenBy(r => r.EventId).Skip(skip).Take(take + 1).ToListAsync(ct).ConfigureAwait(false);
        var more = rows.Count > take;
        if (more)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        await NamesAsync(rows, ct).ConfigureAwait(false);
        await ShapeNamesAsync(rows, ct).ConfigureAwait(false);
        await ShapeJobAsync(rows, ct).ConfigureAwait(false);
        await BlankReasonsAsync(rows, ct).ConfigureAwait(false);
        long total = 0;
        Dictionary<string, long>? sums = null;
        if (summary)
        {
            var byMovement = await q.GroupBy(r => r.Movement).Select(g => new { g.Key, N = g.LongCount() }).ToListAsync(ct).ConfigureAwait(false);
            sums = byMovement.ToDictionary(x => "movement." + x.Key, x => x.N);
            total = byMovement.Sum(x => x.N);
        }

        return new ReportPage([.. rows.Cast<object>()], more, total, sums);
    }

    /// <summary>Why somebody joined, moved or left stays with whoever may read the employment events of that person (R-3264): the others see that it happened, and when.</summary>
    private async Task BlankReasonsAsync(List<MovementRow> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.EventId).ToList();
        var all = db.Database.SqlQueryRaw<MovementRow>(MovementsSql).AsNoTracking().Where(r => ids.Contains(r.EventId));
        var readable = await (await scope.ApplyAsync(all, Target<MovementRow>("hrm.employment_events", r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), "read", Source, ct).ConfigureAwait(false))
            .Select(r => r.EventId).ToListAsync(ct).ConfigureAwait(false);
        foreach (var row in rows.ExceptBy(readable, r => r.EventId))
        {
            row.ReasonCode = null;
        }
    }

    private async Task<ReportPage> CelebrationsAsync(HrFilters f, int skip, int take, bool summary, CancellationToken ct)
    {
        var b = f.Base;
        var start = b.From ?? b.Today;
        var days = f.Days ?? DefaultCelebrationDays;
        var window = CelebrationRules.MonthDays(start, days);
        // A birthday row is listed only where the caller may read that person's date of birth, row by row (R-534, R-611).
        var readable = await BirthDateReadableAsync(Target<CelebrationRow>(PersonAccess.Fields.Resource, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), ct).ConfigureAwait(false);
        Expression<Func<CelebrationRow, bool>> notBirthday = r => r.Kind != HrReportKinds.Birthday;
        var listed = Expression.Lambda<Func<CelebrationRow, bool>>(Expression.OrElse(notBirthday.Body, new Rebind(readable.Parameters[0], notBirthday.Parameters[0]).Visit(readable.Body)!), notBirthday.Parameters);
        var all = db.Database.SqlQueryRaw<CelebrationRow>("select * from hrm.rpt_hr_celebrations").AsNoTracking();
        var scoped = await scope.ApplyAsync(all, Target<CelebrationRow>("hrm.employments", r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), "read", Source, ct).ConfigureAwait(false);
        var q = scoped.Where(r => window.Contains(r.MonthDay))
            .Place(b, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId, r => r.LocationId)
            .Where(listed)
            .Maybe(b.Kind is { Length: > 0 } k ? (Expression<Func<CelebrationRow, bool>>)(r => r.Kind == k) : null)
            .Maybe(await SearchAsync<CelebrationRow>(b.Search, (r, t) => EF.Functions.ILike(r.EmployeeNo, t), (r, t) => EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(r.FirstName + " " + (r.LastName ?? string.Empty)), t), ct).ConfigureAwait(false));

        // The window is at most a year, so its rows are held in memory to be put in order of the day they fall on (a window across New Year wraps).
        var found = await q.ToListAsync(ct).ConfigureAwait(false);
        var end = start.AddDays(days - 1);
        foreach (var r in found)
        {
            r.NextDate = CelebrationRules.NextOccurrence(r.BaseDate, start);
            r.Years = r.NextDate.Year - r.BaseDate.Year;
        }

        var ordered = found.Where(r => r.NextDate <= end).OrderBy(r => r.NextDate).ThenBy(r => r.EmployeeNo, StringComparer.Ordinal).ThenBy(r => r.EmploymentId).ThenBy(r => r.Kind, StringComparer.Ordinal).ToList();
        var page = ordered.Skip(skip).Take(take).ToList();
        await NamesAsync(page, ct).ConfigureAwait(false);
        await ShapeNamesAsync(page, ct).ConfigureAwait(false);
        await ShapeJobAsync(page, ct).ConfigureAwait(false);
        var sums = summary ? ordered.GroupBy(r => r.Kind).ToDictionary(g => "kind." + g.Key, g => (long)g.Count()) : null;
        return new ReportPage([.. page.Cast<object>()], skip + take < ordered.Count, ordered.Count, sums);
    }

    private async Task<ReportPage> DocumentExpiryAsync(HrFilters f, int skip, int take, bool summary, CancellationToken ct)
    {
        var b = f.Base;
        var all = db.Database.SqlQueryRaw<DocumentExpiryRow>("select * from hrm.rpt_hr_document_expiry").AsNoTracking();
        var scoped = await scope.ApplyAsync(all, Target<DocumentExpiryRow>("hrm.employee_documents", r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), "read", Source, ct).ConfigureAwait(false);
        var to = b.To ?? b.Today.AddDays(f.Days ?? DefaultExpiryDays);
        var q = scoped.Between(r => r.ExpiryDate, b.From, to)
            .Place(b, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId, r => r.LocationId)
            .Maybe(b.Status is { Length: > 0 } s ? (Expression<Func<DocumentExpiryRow, bool>>)(r => r.Status == s) : null)
            .Maybe(b.Kind is { Length: > 0 } k ? (Expression<Func<DocumentExpiryRow, bool>>)(r => r.DocumentType == k) : null)
            .Maybe(await SearchAsync<DocumentExpiryRow>(b.Search, (r, t) => EF.Functions.ILike(r.EmployeeNo, t), (r, t) => EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(r.FirstName + " " + (r.LastName ?? string.Empty)), t), ct).ConfigureAwait(false));

        // What the caller may see of a paper depends on its type (field class, "HR only"): decided by the vault's own rule on the paper's entry, before the page is cut.
        var found = await q.OrderBy(r => r.ExpiryDate).ThenBy(r => r.EmployeeNo).ThenBy(r => r.DocumentId).Take(MostDocumentRows).ToListAsync(ct).ConfigureAwait(false);
        var types = await vault.TypesAsync(ct).ConfigureAwait(false);
        var seen = new HashSet<Guid>();
        foreach (var chunk in found.Select(r => r.DocumentId).Chunk(2000))
        {
            var ids = chunk.ToList();
            var entries = await db.Set<EmployeeDocument>().AsNoTracking().Where(d => ids.Contains(d.Id)).ToListAsync(ct).ConfigureAwait(false);
            foreach (var visible in await vault.VisibleAsync(entries, types, ct).ConfigureAwait(false))
            {
                seen.Add(visible.Id);
            }
        }

        var shown = found.Where(r => seen.Contains(r.DocumentId)).ToList();
        foreach (var r in shown)
        {
            r.DaysToExpiry = r.ExpiryDate.DayNumber - b.Today.DayNumber;
        }

        var page = shown.Skip(skip).Take(take).ToList();
        await NamesAsync(page, ct).ConfigureAwait(false);
        await ShapeNamesAsync(page, ct).ConfigureAwait(false);
        await ShapeJobAsync(page, ct).ConfigureAwait(false);
        var sums = summary ? shown.GroupBy(r => r.Status).ToDictionary(g => "status." + g.Key, g => (long)g.Count()) : null;
        return new ReportPage([.. page.Cast<object>()], skip + take < shown.Count, shown.Count, sums);
    }

    // ---- shared steps ----

    /// <summary>The names of the units, branches and locations of the rows (English name, else the code), looked up once per kind for the whole page.</summary>
    private async Task NamesAsync(IReadOnlyCollection<IPlacedRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var units = await LookupAsync(OrgRecordKind.OrgUnit, rows.Select(r => r.OrgUnitId), ct).ConfigureAwait(false);
        var branches = await LookupAsync(OrgRecordKind.Branch, rows.Select(r => r.BranchId), ct).ConfigureAwait(false);
        var locations = await LookupAsync(OrgRecordKind.Location, rows.Select(r => r.LocationId), ct).ConfigureAwait(false);
        foreach (var r in rows)
        {
            if (r.OrgUnitId is { } u && units.TryGetValue(u, out var un))
            {
                r.UnitName = un;
            }

            if (r.BranchId is { } br && branches.TryGetValue(br, out var bn))
            {
                r.BranchName = bn;
            }

            if (r.LocationId is { } l && locations.TryGetValue(l, out var ln))
            {
                r.LocationName = ln;
            }
        }
    }

    private async Task<Dictionary<Guid, string>> LookupAsync(OrgRecordKind kind, IEnumerable<Guid?> ids, CancellationToken ct)
    {
        var wanted = ids.OfType<Guid>().Distinct().ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        return (await org.FindAsync(kind, wanted, ct).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Name.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en) ? en : r.Code);
    }

    /// <summary>
    /// A date of birth the caller's roles may not read is left blank (GHR-06), row by row (R-534, R-611): the rows of the page whose date of birth is readable
    /// are asked of the database with the same predicate as the age filter and the birthdays.
    /// </summary>
    private async Task BlankBirthDatesAsync(List<EmployeeRow> rows, CancellationToken ct)
    {
        var withDate = rows.Where(r => r.DateOfBirth is not null).Select(r => r.EmploymentId).Distinct().ToList();
        if (withDate.Count == 0)
        {
            return;
        }

        var readable = await BirthDateReadableAsync(Target<EmployeeRow>(PersonAccess.Fields.Resource, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), ct).ConfigureAwait(false);
        var open = (await db.Database.SqlQueryRaw<EmployeeRow>("select * from hrm.rpt_hr_employees").AsNoTracking()
            .Where(r => withDate.Contains(r.EmploymentId)).Where(readable).Select(r => r.EmploymentId).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        foreach (var r in rows.Where(r => !open.Contains(r.EmploymentId)))
        {
            r.DateOfBirth = null;
        }
    }

    private sealed class Rebind(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }

    private static ScopeTarget<T> Target<T>(string resource, Expression<Func<T, Guid?>> company, Expression<Func<T, Guid?>> employment, Expression<Func<T, Guid?>> unit, Expression<Func<T, Guid?>> branch)
        where T : class =>
        new(resource, new Dictionary<ScopeDimension, Expression<Func<T, Guid?>>>
        {
            [ScopeDimension.Company] = company, [ScopeDimension.Employment] = employment, [ScopeDimension.OrgUnit] = unit, [ScopeDimension.Branch] = branch,
        }, new Dictionary<string, Expression<Func<T, string?>>>());

    /// <summary>A case-insensitive "contains" test (the text is a pattern with % and _ escaped), or null when there is no search text.</summary>
    private static Expression<Func<T, bool>>? Search<T>(string? text, Expression<Func<T, string, bool>> test)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var pattern = global::Erp.BuildingBlocks.Infrastructure.Persistence.ListSearch.Pattern(text);
        var body = new ReplaceParameter(test.Parameters[1], Expression.Constant(pattern)).Visit(test.Body)!;
        return Expression.Lambda<Func<T, bool>>(body, test.Parameters[0]);
    }

    private sealed class ReplaceParameter(ParameterExpression parameter, Expression replacement) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == parameter ? replacement : node;
    }
}

/// <summary>The query after defaults (see <c>HrReportService.ResolveAsync</c>): the shared filters of the attendance reports, plus the as-of day, the window of days, the grade and the strength grouping.</summary>
internal sealed record HrFilters(ResolvedFilters Base, DateOnly AsOf, int? Days, Guid? GradeId, string GroupBy, string? Gender = null, int? AgeFrom = null, int? AgeTo = null);
