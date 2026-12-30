using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>
/// The generic registers (slice S1.46a Build item 2, Q3; FR-HRM-CPL-02): a neutral <b>muster roll</b> (the monthly attendance summary per employee, from the S1.30b report over attendance days) and a neutral
/// <b>wage register</b> (one row per employee of a finalized pay run, from the run's results), with the columns a template chooses. Both read through the services that already apply permissions, data
/// scope and field security (attendance reports; payroll results with the salary class), so nothing is shown that the caller could not see there; amounts come as exact decimal text and are blank
/// without the salary class. No official layout lives here: an official variant replaces the template through the pack (CPL-04).
/// </summary>
internal sealed class RegisterService(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IAttendanceReportService attendance,
    IPayRunService runs,
    ISensitiveAccessLog accessLog) : IRegisterService
{
    private const int MostRows = 500;
    private static readonly string[] FinalRunStatuses = ["locked", "paid", "posted", "closed"];
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The column with the employee's name; on the muster roll it follows the field rules of the persons as the report behind it does (X3, R-3350).</summary>
    internal const string NameColumn = "employeeName";

    private bool _namesShown;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> CatalogueAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.RegistersRun, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var registers = new List<object>();
        foreach (var kind in ComplianceRules.RegisterKinds)
        {
            registers.Add(new { kind, columns = await ColumnKeysAsync(kind, companyId, cancellationToken).ConfigureAwait(false) });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { registers });
    }

    public async Task<IReadOnlyList<string>> ColumnKeysAsync(string registerKind, Guid? companyId, CancellationToken cancellationToken)
    {
        if (registerKind == ComplianceRules.MusterRoll)
        {
            return ComplianceRules.MusterColumns;
        }

        if (registerKind != ComplianceRules.WageRegister)
        {
            return [];
        }

        var components = db.Set<PayComponent>().AsNoTracking().Where(c => !c.IsDeleted);
        if (companyId is { } company)
        {
            components = components.Where(c => c.CompanyId == company);
        }

        var codes = await components.Select(c => c.Code).Distinct().OrderBy(c => c).Take(ComplianceRules.MostColumns * 5).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. ComplianceRules.WageColumns, .. codes.Where(c => ComplianceRules.ComponentColumn.IsMatch("component:" + c)).Select(c => "component:" + c)];
    }

    public async Task<PeopleResult> RunAsync(Guid templateId, RegisterQuery query, int? limit, int? offset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(CompliancePermissions.RegistersRun, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var template = await db.Set<StatutoryReturnTemplate>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == templateId && t.IsActive, cancellationToken).ConfigureAwait(false);
        if (template is null || !await scope.AllowsActionAsync(template, StatutoryReturnTemplateAccess.Scope, CompliancePermissions.RegistersRun, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (template is not { Kind: ComplianceKinds.Register, RegisterKind: { } kind })
        {
            return PeopleResult.Conflict(ComplianceErrors.TemplateNotRegister);
        }

        var take = Math.Clamp(limit ?? 100, 1, MostRows);
        var skip = Math.Max(0, offset ?? 0);
        var effective = query with { CompanyId = template.CompanyId };
        var page = await PageAsync(kind, effective, skip, take, cancellationToken).ConfigureAwait(false);
        if (page.Failure is not null)
        {
            return page.Failure;
        }

        var columns = template.Layout.RootElement.GetProperty("columns").EnumerateArray()
            .Select(c => (Field: c.GetProperty("field").GetString()!, Label: c.GetProperty("label").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal))).ToList();
        if (_namesShown && columns.Exists(c => c.Field == NameColumn))
        {
            await accessLog.RecordAsync(PersonAccess.Fields.Resource, null, [Reports.NamedRows.FirstName, Reports.NamedRows.LastName], "view", page.Rows.Count, cancellationToken).ConfigureAwait(false);
        }

        var items = page.Rows.Select(r => columns.ToDictionary(c => c.Field, c => r[c.Field]?.GetValue<string>(), StringComparer.Ordinal)).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            template = new { template.Id, template.Code, name = ComplianceService.Names(template.NameI18n), kind, template.FileType, template.VersionNo },
            companyId = template.CompanyId,
            columns = columns.Select(c => new { field = c.Field, label = c.Label }).ToList(),
            items,
            more = page.Next is not null,
            next = page.Next,
            total = page.Total,
        });
    }

    public async Task<(IReadOnlyList<JsonObject> Rows, int? Next, IReadOnlyList<string> Shown)?> ReadRowsAsync(string registerKind, RegisterQuery query, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(CompliancePermissions.RegistersRun, cancellationToken).ConfigureAwait(false) || !ComplianceRules.RegisterKinds.Contains(registerKind, StringComparer.Ordinal))
        {
            return null;
        }

        var page = await PageAsync(registerKind, query, Math.Max(0, offset), Math.Clamp(limit, 1, MostRows), cancellationToken).ConfigureAwait(false);
        return page.Failure is not null ? null : (page.Rows, page.Next, _namesShown ? [NameColumn] : []);
    }

    // ------------------------------------------------------------------ sources

    private async Task<(PeopleResult? Failure, IReadOnlyList<JsonObject> Rows, int? Next, int? Total)> PageAsync(string kind, RegisterQuery query, int offset, int limit, CancellationToken cancellationToken) =>
        kind == ComplianceRules.MusterRoll ? await MusterAsync(query, offset, limit, cancellationToken).ConfigureAwait(false) : await WagesAsync(query, offset, limit, cancellationToken).ConfigureAwait(false);

    /// <summary>The monthly attendance summary per employee (the report's own permission, data scope and ordering apply).</summary>
    private async Task<(PeopleResult? Failure, IReadOnlyList<JsonObject> Rows, int? Next, int? Total)> MusterAsync(RegisterQuery query, int offset, int limit, CancellationToken cancellationToken)
    {
        if (query.From is null)
        {
            return (PeopleResult.Fields(new Dictionary<string, string[]> { ["from"] = [ComplianceErrors.PeriodRequired] }), [], null, null);
        }

        var q = new AttendanceReportQuery { CompanyId = query.CompanyId, From = query.From, To = query.To ?? query.From, Search = query.Search };
        if (q.To is { } to && to.DayNumber - q.From!.Value.DayNumber > 366)
        {
            return (PeopleResult.Fields(new Dictionary<string, string[]> { ["to"] = [ComplianceErrors.RangeTooLong] }), [], null, null);
        }

        var page = await attendance.ReadRowsAsync(AttendanceReportCodes.MusterMonthly, q, offset, limit, cancellationToken).ConfigureAwait(false);
        if (page is not { } p)
        {
            return (PeopleResult.Forbidden(), [], null, null);
        }

        _namesShown |= p.Shown.Count > 0;
        var rows = p.Rows.Select(r =>
        {
            var row = new JsonObject();
            foreach (var column in ComplianceRules.MusterColumns)
            {
                row[column] = column == NameColumn
                    ? ((r["firstName"]?.ToString() ?? string.Empty) + " " + (r["lastName"]?.ToString() ?? string.Empty)).Trim()
                    : Text(r[column]);
            }

            return row;
        }).ToList();
        return (null, rows, p.Next, null);
    }

    /// <summary>One row per employee of a finalized run, in the order of the employee numbers; amounts exactly as the results service shows them (nothing without the salary class).</summary>
    private async Task<(PeopleResult? Failure, IReadOnlyList<JsonObject> Rows, int? Next, int? Total)> WagesAsync(RegisterQuery query, int offset, int limit, CancellationToken cancellationToken)
    {
        if (query.PayRunId is not { } runId || runId == Guid.Empty)
        {
            return (PeopleResult.Fields(new Dictionary<string, string[]> { ["payRunId"] = [ComplianceErrors.RunRequired] }), [], null, null);
        }

        var answer = await runs.ResultsAsync(runId, null, cancellationToken).ConfigureAwait(false);
        if (answer.Outcome != PeopleOutcome.Done)
        {
            return (answer, [], null, null);
        }

        var body = JsonSerializer.SerializeToNode(answer.Body, Web)!.AsObject();
        if (!FinalRunStatuses.Contains(body["status"]?.GetValue<string>() ?? string.Empty, StringComparer.Ordinal))
        {
            return (PeopleResult.Conflict(ComplianceErrors.RunNotFinal), [], null, null);
        }

        var items = body["items"]!.AsArray().Select(i => i!.AsObject()).OrderBy(i => i["employeeNo"]?.GetValue<string>(), StringComparer.Ordinal).ThenBy(i => i["employmentId"]?.ToString(), StringComparer.Ordinal).ToList();
        var slice = items.Skip(offset).Take(limit).ToList();
        var ids = slice.Select(i => i["employmentId"]!.GetValue<Guid>()).ToList();
        var names = await (from e in db.Set<Employment>().AsNoTracking() join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id where ids.Contains(e.Id) select new { e.Id, p.FirstName, p.LastName })
            .ToDictionaryAsync(x => x.Id, x => (x.FirstName + " " + x.LastName).Trim(), cancellationToken).ConfigureAwait(false);
        var rows = slice.Select(i =>
        {
            var row = new JsonObject
            {
                ["employeeNo"] = Text(i["employeeNo"]),
                ["employeeName"] = names.GetValueOrDefault(i["employmentId"]!.GetValue<Guid>()),
                ["workedDays"] = Text(i["workedDays"]),
                ["paidDays"] = Text(i["paidDays"]),
                ["gross"] = Text(i["gross"]),
                ["deductions"] = Text(i["deductions"]),
                ["net"] = Text(i["net"]),
                ["employerCost"] = Text(i["employerCost"]),
            };
            foreach (var line in i["lines"]?.AsArray().Select(l => l!.AsObject()) ?? [])
            {
                if (line["amount"] is { } amount && line["componentCode"]?.GetValue<string>() is { } code)
                {
                    var key = "component:" + code;
                    var sum = (row[key] is { } have ? Decimal(have) : 0m) + Decimal(amount);
                    row[key] = sum.ToString(CultureInfo.InvariantCulture);
                }
            }

            return row;
        }).ToList();
        return (null, rows, offset + limit < items.Count ? offset + limit : null, items.Count);
    }

    private static decimal Decimal(JsonNode node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? decimal.Parse(s, CultureInfo.InvariantCulture) : node.GetValue<decimal>();

    /// <summary>A value as text: numbers keep their exact digits, dates are ISO, missing stays missing.</summary>
    private static string? Text(JsonNode? node) =>
        node switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => node.ToJsonString().Trim('"'),
        };
}
