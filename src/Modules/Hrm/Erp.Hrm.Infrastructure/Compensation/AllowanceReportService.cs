using System.Globalization;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Policies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// Allowances and perquisites by employee and type (slice S1.44a Build item 4; FR-HRM-CMP-03, GHR-06): the fixed amounts of the pay components of kind earning, reimbursement and
/// informational that each person in the caller's data scope has in force on a day (default today), from their compensation assignment, with the total per component and currency.
/// The definitions of allowances and perquisites are the pay components of S1.34; this is only the report. Amounts are salary-class: the caller needs <c>hrm.comp.allowances.read</c>, the pay
/// permission and edit-free read access to the amount field, and every answer is access-logged. Amounts are decimal text-safe numbers, never floats; totals are never mixed across currencies.
/// </summary>
internal sealed class AllowanceReportService(
    HrmDbContext db,
    IClock clock,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    EmploymentApplier applier,
    ISensitiveAccessLog accessLog) : IAllowanceReportService
{
    public const string KindUnknown = "errors.hrm.comp.allowance_kind_unknown";
    public const string NoSalaryAccess = "errors.hrm.comp.salary_class_required";

    private static readonly string[] Kinds = ["earning", "reimbursement", "informational"];
    private static readonly string[] LogFields = ["amount"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ReportAsync(AllowanceReportQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var read = await ReadAsync(query, cancellationToken).ConfigureAwait(false);
        if (read.Failure is { } failure)
        {
            return failure;
        }

        var rows = read.Rows!;
        var totals = rows.Where(r => r.Amount is not null).GroupBy(r => (r.ComponentId, r.Currency)).Select(g => new
        {
            componentId = g.Key.ComponentId, componentCode = g.First().Code, kind = g.First().Kind, currencyCode = g.Key.Currency, people = g.Count(), total = g.Sum(x => x.Amount!.Value),
        }).OrderBy(t => t.componentCode, StringComparer.Ordinal).ThenBy(t => t.currencyCode, StringComparer.Ordinal).ToList();
        await accessLog.RecordAsync("hrm.compensation_lines", read.CompanyId, LogFields, "view", rows.Count, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId = read.CompanyId, asOf = read.Day,
            rows = rows.Select(r => new
            {
                r.EmploymentId, r.EmployeeNo, r.Name, componentId = r.ComponentId, componentCode = r.Code, componentName = r.ComponentName, kind = r.Kind, currencyCode = r.Currency, amount = r.Amount, percent = r.Percent,
            }).ToList(),
            totals,
        });
    }

    public async Task<IReadOnlyList<JsonObject>?> RowsAsync(AllowanceReportQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var read = await ReadAsync(query, cancellationToken).ConfigureAwait(false);
        if (read.Failure is not null)
        {
            return null;
        }

        await accessLog.RecordAsync("hrm.compensation_lines", read.CompanyId, LogFields, "export", read.Rows!.Count, cancellationToken).ConfigureAwait(false);
        return [.. read.Rows!.Select(r => new JsonObject
        {
            ["employeeNo"] = r.EmployeeNo, ["name"] = r.Name, ["componentCode"] = r.Code, ["componentName"] = r.ComponentName, ["kind"] = r.Kind, ["currencyCode"] = r.Currency,
            ["amount"] = r.Amount?.ToString("0.####", CultureInfo.InvariantCulture), ["percent"] = r.Percent?.ToString("0.####", CultureInfo.InvariantCulture),
        })];
    }

    private sealed record Row(Guid EmploymentId, string EmployeeNo, string Name, Guid ComponentId, string Code, string ComponentName, string Kind, string Currency, decimal? Amount, decimal? Percent);

    private sealed record Read(PeopleResult? Failure, Guid CompanyId, DateOnly Day, List<Row>? Rows);

    private async Task<Read> ReadAsync(AllowanceReportQuery q, CancellationToken ct)
    {
        if (q.CompanyId is not { } company)
        {
            return new Read(PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [PersonService.Required] }), Guid.Empty, default, null);
        }

        if (!await permissions.HasPermissionAsync(CompensationPermissions.AllowancesRead, ct).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(PayPermissions.CompensationRead, ct).ConfigureAwait(false))
        {
            return new Read(PeopleResult.Forbidden(), company, default, null);
        }

        if (q.Kind is { Length: > 0 } kind && !Kinds.Contains(kind))
        {
            return new Read(PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [KindUnknown] }), company, default, null);
        }

        // The amounts are salary-class: without access to the field the report is refused, never shown with blanks.
        if ((await fields.ForAsync(CompensationLineAccess.Fields, "read", company, ct).ConfigureAwait(false)).Of("amount") == FieldAccessLevel.Hidden)
        {
            return new Read(PeopleResult.Forbidden(NoSalaryAccess), company, default, null);
        }

        if ((await db.Database.SqlQuery<int>($"select count(*)::int as \"Value\" from org.companies where id = {company}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault() == 0)
        {
            return new Read(PeopleResult.NotFound, company, default, null); // a company of another customer is not found, never described
        }

        var day = q.AsOf ?? await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        var employments = await scope.ApplyActionAsync(db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && (e.Status == "active" || e.Status == "on_notice")), EmploymentAccess.Scope, CompensationPermissions.AllowancesRead, Source, ct).ConfigureAwait(false);
        // People whose pay the caller may read: a role that reads pay and shows its amounts covers them (S1.84b, R-2297), not only the right to read their employment.
        employments = (await scope.ApplyActionAsync(employments, EmploymentAccess.Scope, PayPermissions.CompensationRead, Source, ct).ConfigureAwait(false))
            .Where((await fields.PlanAsync(CompensationLineAccess.Fields, EmploymentAccess.Scope, "read", Source, ct).ConfigureAwait(false)).RowsWhere("amount", FieldAccessLevel.ReadOnly));
        var kinds = q.Kind is { Length: > 0 } one ? new[] { one } : Kinds;
        var query = from e in employments
                    join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                    join c in db.Set<CompensationAssignment>().AsNoTracking() on e.Id equals c.EmploymentId
                    join l in db.Set<CompensationLine>().AsNoTracking() on c.Id equals l.AssignmentId
                    join k in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals k.Id
                    where c.ValidFrom <= day && (c.ValidTo == null || c.ValidTo > day) && kinds.Contains(k.Kind) && (l.Amount != null || l.Percent != null) && !k.IsDeleted
                          && (q.ComponentId == null || k.Id == q.ComponentId)
                    orderby e.EmployeeNo, k.Code
                    select new { e.Id, e.EmployeeNo, Person = p, ComponentId = k.Id, k.Code, k.NameI18n, k.Kind, c.CurrencyCode, l.Amount, l.Percent };
        var rows = (await query.ToListAsync(ct).ConfigureAwait(false)).Select(x => new Row(x.Id, x.EmployeeNo, PersonService.DisplayName(x.Person), x.ComponentId, x.Code,
            PolicyAttributeReader.Names(x.NameI18n).Values.FirstOrDefault() ?? x.Code, x.Kind, x.CurrencyCode, x.Amount, x.Percent)).ToList();
        if (q.Search is { Length: > 0 } search)
        {
            rows = [.. rows.Where(r => r.EmployeeNo.Contains(search, StringComparison.OrdinalIgnoreCase) || r.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || r.Code.Contains(search, StringComparison.OrdinalIgnoreCase))];
        }

        return new Read(null, company, day, rows);
    }
}

/// <summary>The allowances report as an exportable list (slice S1.44a Build item 4, FR-HRM-CMP-03, FR-ADM-DAT-04; export type <c>hrm.rpt_comp_allowances</c>): the export engine asks as the requester, so the permission, scope and salary class of the report apply exactly as on screen.</summary>
internal sealed class AllowanceExportReader(IServiceProvider services) : Erp.Kernel.Contracts.Itg.IExportRowReader
{
    public const string ExportType = "hrm.rpt_comp_allowances";

    public string Code => ExportType;

    public string ReadPermission => CompensationPermissions.AllowancesRead;

    /// <summary>Pay of people (R-2626).</summary>
    public bool HoldsPay => true;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    private static readonly (string Key, string Name)[] Columns =
    [
        ("employeeNo", "employeeNo"), ("name", "name"), ("componentCode", "componentCode"), ("componentName", "componentName"), ("kind", "kind"), ("currencyCode", "currencyCode"), ("amount", "amount"), ("percent", "percent"),
    ];

    public Task<IReadOnlyList<(Erp.Kernel.Contracts.Itg.ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(Erp.Kernel.Contracts.Itg.ExportColumn, string)>>([.. Columns.Select(c => (new Erp.Kernel.Contracts.Itg.ExportColumn(c.Key, c.Name, c.Key is "amount" or "percent" ? "salary" : null, false), "visible"))]);

    public async Task<Erp.Kernel.Contracts.Itg.ExportPage> ReadPageAsync(Erp.Kernel.Contracts.Itg.ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = query.Filter.ValueKind == System.Text.Json.JsonValueKind.Object
            ? System.Text.Json.JsonSerializer.Deserialize<AllowanceReportQuery>(query.Filter.GetRawText(), System.Text.Json.JsonSerializerOptions.Web) ?? new AllowanceReportQuery()
            : new AllowanceReportQuery();
        var request = new AllowanceReportQuery { CompanyId = filter.CompanyId, AsOf = filter.AsOf, ComponentId = filter.ComponentId, Kind = filter.Kind, Search = filter.Search ?? query.Search };
        var all = await services.GetRequiredService<IAllowanceReportService>().RowsAsync(request, cancellationToken).ConfigureAwait(false);
        var offset = int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : 0;
        if (all is null)
        {
            return new Erp.Kernel.Contracts.Itg.ExportPage(new List<JsonObject>(), null, []);
        }

        var page = all.Skip(offset).Take(limit).ToList();
        return new Erp.Kernel.Contracts.Itg.ExportPage(page, offset + page.Count < all.Count ? (offset + page.Count).ToString(CultureInfo.InvariantCulture) : null, []);
    }
}
