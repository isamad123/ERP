using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Timesheets;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Timesheets;

/// <summary>An entry of a sent or approved week (view <c>hrm.rpt_att_timesheet_entries</c>, rules.yaml S1.90): the view has no draft and no replaced version.</summary>
internal sealed class TimesheetEntryRow
{
    [Column("id")] public Guid Id { get; set; }
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("timesheet_id")] public Guid TimesheetId { get; set; }
    [Column("week_start")] public DateOnly WeekStart { get; set; }
    [Column("week_end")] public DateOnly WeekEnd { get; set; }
    [Column("approved")] public bool Approved { get; set; }
    [Column("latest")] public bool Latest { get; set; }
    [Column("employment_id")] public Guid EmploymentId { get; set; }
    [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
    [Column("work_date")] public DateOnly WorkDate { get; set; }
    [Column("project_id")] public Guid ProjectId { get; set; }
    [Column("client_id")] public Guid? ClientId { get; set; }
    [Column("task_id")] public Guid? TaskId { get; set; }
    [Column("billable")] public bool Billable { get; set; }
    [Column("minutes")] public int Minutes { get; set; }
    [Column("note")] public string? Note { get; set; }
}

/// <summary>
/// The timesheet reports (slice S1.90, FR-HRM-ATT-22, R-2733). Both read the same scoped rows, so the hours of a line equal the entries behind it. Approved hours only; with <c>waiting</c> the
/// newest sent version of each week counts, so a correction that waits stands in place of the version it would replace and no hour counts twice. Added up in the database, in whole minutes.
/// </summary>
internal sealed class TimesheetReportService(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, TimesheetData data) : ITimesheetReportService
{
    private const int MostGroups = 5_000;
    private const int MostPage = 500;

    private static readonly ScopeTarget<TimesheetEntryRow> Target = new(
        "hrm.timesheet_reports",
        new Dictionary<ScopeDimension, Expression<Func<TimesheetEntryRow, Guid?>>> { [ScopeDimension.Company] = r => r.CompanyId, [ScopeDimension.Employment] = r => r.EmploymentId },
        new Dictionary<string, Expression<Func<TimesheetEntryRow, string?>>>());

    private sealed record Line(Guid? Id, DateOnly? Period, DateOnly? PeriodEnd, long Minutes, long Billable);

    public async Task<PeopleResult> RunAsync(string code, TimesheetReportQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        var (rows, refusal) = await RowsAsync(code, query, ct).ConfigureAwait(false);
        if (rows is null)
        {
            return refusal!;
        }

        var offset = Math.Max(0, query.Offset ?? 0);
        var limit = Math.Clamp(query.Limit ?? 100, 1, MostPage);
        var totals = await rows.GroupBy(_ => 1).Select(g => new { Minutes = g.Sum(r => (long)r.Minutes), Billable = g.Sum(r => r.Billable ? (long)r.Minutes : 0) }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        List<object> items;
        int total;
        if (code == TimesheetReportCodes.Entries)
        {
            total = await rows.CountAsync(ct).ConfigureAwait(false);
            var page = await EntryPageAsync(rows, offset, limit, ct).ConfigureAwait(false);
            var names = await NamesAsync(page, "view", ct).ConfigureAwait(false);
            items = [.. page.Select(r => (object)new
            {
                id = r.Id, timesheetId = r.TimesheetId, date = r.WorkDate, employeeNo = r.EmployeeNo, name = names.People.GetValueOrDefault(r.EmploymentId).Name, project = names.Project(r.ProjectId),
                client = names.Client(r.ClientId), task = names.Task(r.TaskId), billable = r.Billable, minutes = r.Minutes, note = r.Note, approved = r.Approved,
            })];
        }
        else
        {
            if (await GroupsAsync(rows, query, ct).ConfigureAwait(false) is not { } lines)
            {
                return PeopleResult.Invalid(TimesheetRules.ReportTooLarge);
            }

            total = lines.Count;
            var page = lines.Skip(offset).Take(limit).ToList();
            var names = await GroupNamesAsync(query.By!, page, "view", ct).ConfigureAwait(false);
            items = [.. page.Select(l => (object)new
            {
                id = l.Id, code = names.GetValueOrDefault(l.Id ?? Guid.Empty).Code, name = names.GetValueOrDefault(l.Id ?? Guid.Empty).Name, period = l.Period, periodEnd = l.PeriodEnd, minutes = l.Minutes,
                billableMinutes = l.Billable, billableShare = TimesheetRules.Share(l.Billable, l.Minutes),
            })];
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            code, total, offset, items, minutes = totals?.Minutes ?? 0, billableMinutes = totals?.Billable ?? 0, billableShare = TimesheetRules.Share(totals?.Billable ?? 0, totals?.Minutes ?? 0),
        });
    }

    public async Task<(IReadOnlyList<JsonObject> Rows, int? Next, string? Refusal)> ReadRowsAsync(string code, TimesheetReportQuery query, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        var (rows, refusal) = await RowsAsync(code, query, ct).ConfigureAwait(false);
        if (rows is null)
        {
            return ([], null, refusal!.FieldErrors?.Values.First()[0] ?? refusal.Error);
        }

        var take = Math.Clamp(limit, 1, MostPage);
        if (code == TimesheetReportCodes.Entries)
        {
            var page = await EntryPageAsync(rows, offset, take, ct).ConfigureAwait(false);
            var names = await NamesAsync(page, "export", ct).ConfigureAwait(false);
            return ([.. page.Select(r => new JsonObject
            {
                ["date"] = r.WorkDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), ["employeeNo"] = r.EmployeeNo, ["name"] = names.People.GetValueOrDefault(r.EmploymentId).Name,
                ["clientCode"] = names.Client(r.ClientId)?.Code, ["client"] = names.Client(r.ClientId)?.Text, ["projectCode"] = names.Project(r.ProjectId)?.Code, ["project"] = names.Project(r.ProjectId)?.Text,
                ["taskCode"] = names.Task(r.TaskId)?.Code, ["task"] = names.Task(r.TaskId)?.Text, ["billable"] = r.Billable, ["minutes"] = r.Minutes, ["hours"] = TimesheetRules.Hours(r.Minutes),
                ["note"] = r.Note, ["approved"] = r.Approved,
            })], page.Count == take ? offset + take : null, null);
        }

        if (await GroupsAsync(rows, query, ct).ConfigureAwait(false) is not { } lines)
        {
            return ([], null, TimesheetRules.ReportTooLarge);
        }

        var part = lines.Skip(offset).Take(take).ToList();
        var labels = await GroupNamesAsync(query.By!, part, "export", ct).ConfigureAwait(false);
        return ([.. part.Select(l => new JsonObject
        {
            ["code"] = labels.GetValueOrDefault(l.Id ?? Guid.Empty).Code, ["name"] = labels.GetValueOrDefault(l.Id ?? Guid.Empty).Text,
            ["period"] = l.Period?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), ["minutes"] = l.Minutes, ["hours"] = TimesheetRules.Hours(l.Minutes),
            ["billableMinutes"] = l.Billable, ["billableHours"] = TimesheetRules.Hours(l.Billable), ["billableShare"] = TimesheetRules.Share(l.Billable, l.Minutes),
        })], offset + part.Count < lines.Count ? offset + part.Count : null, null);
    }

    // ------------------------------------------------------------------ the rows both reports read

    private async Task<(IQueryable<TimesheetEntryRow>? Rows, PeopleResult? Refusal)> RowsAsync(string code, TimesheetReportQuery q, CancellationToken ct)
    {
        if (!TimesheetReportCodes.All.Contains(code, StringComparer.Ordinal))
        {
            return (null, PeopleResult.NotFound);
        }

        if (!await permissions.HasPermissionAsync(TimesheetPermissions.ReportsRead, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        if (q.From is not { } from || q.To is not { } to || to < from || to.DayNumber - from.DayNumber >= TimesheetRules.MostReportDays || !TimesheetRules.Known(from) || !TimesheetRules.Known(to))
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["from"] = [TimesheetRules.RangeInvalid] }));
        }

        if (code == TimesheetReportCodes.Hours && (!TimesheetReportCodes.Groups.Contains(q.By, StringComparer.Ordinal) || (q.Period is not null && !TimesheetReportCodes.Periods.Contains(q.Period, StringComparer.Ordinal))))
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["by"] = [TimesheetRules.GroupUnknown] }));
        }

        var rows = await scope.ApplyAsync(db.Database.SqlQueryRaw<TimesheetEntryRow>("select * from hrm.rpt_att_timesheet_entries").AsNoTracking(), Target, "read", new DbContextScopeSource(db), ct).ConfigureAwait(false);
        rows = rows.Where(r => r.WorkDate >= from && r.WorkDate <= to);
        rows = q.Waiting == true ? rows.Where(r => r.Latest) : rows.Where(r => r.Approved);
        if (q.CompanyId is { } company)
        {
            rows = rows.Where(r => r.CompanyId == company);
        }

        if (q.ProjectId is { } project)
        {
            rows = rows.Where(r => r.ProjectId == project);
        }

        if (q.NoClient == true)
        {
            rows = rows.Where(r => r.ClientId == null);
        }
        else if (q.ClientId is { } client)
        {
            rows = rows.Where(r => r.ClientId == client);
        }

        if (q.EmploymentId is { } employment)
        {
            rows = rows.Where(r => r.EmploymentId == employment);
        }

        return (rows, null);
    }

    private static Task<List<TimesheetEntryRow>> EntryPageAsync(IQueryable<TimesheetEntryRow> rows, int offset, int limit, CancellationToken ct) =>
        rows.OrderBy(r => r.WorkDate).ThenBy(r => r.EmployeeNo).ThenBy(r => r.Id).Skip(offset).Take(limit).ToListAsync(ct);

    /// <summary>The lines of the hours report, ordered by code and period; null when there are more than a report can show (refused, never cut short).</summary>
    private async Task<List<Line>?> GroupsAsync(IQueryable<TimesheetEntryRow> rows, TimesheetReportQuery q, CancellationToken ct)
    {
        var keyed = q.By switch
        {
            "client" => rows.Select(r => new { Id = r.ClientId, r.WeekStart, r.WeekEnd, r.WorkDate, r.Minutes, r.Billable }),
            "person" => rows.Select(r => new { Id = (Guid?)r.EmploymentId, r.WeekStart, r.WeekEnd, r.WorkDate, r.Minutes, r.Billable }),
            _ => rows.Select(r => new { Id = (Guid?)r.ProjectId, r.WeekStart, r.WeekEnd, r.WorkDate, r.Minutes, r.Billable }),
        };
        var lines = q.Period switch
        {
            "week" => (await keyed.GroupBy(r => new { r.Id, r.WeekStart, r.WeekEnd }).Select(g => new { g.Key, Minutes = g.Sum(r => (long)r.Minutes), Billable = g.Sum(r => r.Billable ? (long)r.Minutes : 0) })
                .Take(MostGroups + 1).ToListAsync(ct).ConfigureAwait(false)).ConvertAll(g => new Line(g.Key.Id, g.Key.WeekStart, g.Key.WeekEnd, g.Minutes, g.Billable)),
            "month" => (await keyed.GroupBy(r => new { r.Id, r.WorkDate.Year, r.WorkDate.Month }).Select(g => new { g.Key, Minutes = g.Sum(r => (long)r.Minutes), Billable = g.Sum(r => r.Billable ? (long)r.Minutes : 0) })
                .Take(MostGroups + 1).ToListAsync(ct).ConfigureAwait(false)).ConvertAll(g => new Line(g.Key.Id, new DateOnly(g.Key.Year, g.Key.Month, 1), new DateOnly(g.Key.Year, g.Key.Month, DateTime.DaysInMonth(g.Key.Year, g.Key.Month)), g.Minutes, g.Billable)),
            _ => (await keyed.GroupBy(r => r.Id).Select(g => new { g.Key, Minutes = g.Sum(r => (long)r.Minutes), Billable = g.Sum(r => r.Billable ? (long)r.Minutes : 0) })
                .Take(MostGroups + 1).ToListAsync(ct).ConfigureAwait(false)).ConvertAll(g => new Line(g.Key, null, null, g.Minutes, g.Billable)),
        };
        if (lines.Count > MostGroups)
        {
            return null;
        }

        var ids = lines.Where(l => l.Id is not null).Select(l => l.Id!.Value).Distinct().ToList();
        var codes = q.By switch
        {
            "client" => await db.Set<TimesheetClient>().AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Code, ct).ConfigureAwait(false),
            "person" => await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false),
            _ => await db.Set<TimesheetProject>().AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Code, ct).ConfigureAwait(false),
        };
        return [.. lines.OrderBy(l => l.Id is null).ThenBy(l => l.Id is { } id ? codes[id] : null, StringComparer.Ordinal).ThenBy(l => l.Id).ThenBy(l => l.Period)];
    }

    // ------------------------------------------------------------------ names

    /// <summary>Code and name of a list entry: the names by language for the screen, one text for a file.</summary>
    internal sealed record Label(string Code, JsonElement Name, [property: System.Text.Json.Serialization.JsonIgnore] string Text);

    private sealed record EntryNames(Dictionary<Guid, (string No, string? Name)> People, Dictionary<Guid, Label> Lists)
    {
        public Label? Project(Guid id) => Lists.GetValueOrDefault(id);

        public Label? Client(Guid? id) => id is { } known ? Lists.GetValueOrDefault(known) : null;

        public Label? Task(Guid? id) => id is { } known ? Lists.GetValueOrDefault(known) : null;
    }

    private async Task<EntryNames> NamesAsync(List<TimesheetEntryRow> page, string action, CancellationToken ct)
    {
        var projects = page.Select(r => r.ProjectId).Distinct().ToList();
        var clients = page.Where(r => r.ClientId is not null).Select(r => r.ClientId!.Value).Distinct().ToList();
        var tasks = page.Where(r => r.TaskId is not null).Select(r => r.TaskId!.Value).Distinct().ToList();
        var lists = new Dictionary<Guid, Label>();
        foreach (var x in await db.Set<TimesheetProject>().AsNoTracking().Where(p => projects.Contains(p.Id)).Select(p => new { p.Id, p.Code, p.NameI18n }).ToListAsync(ct).ConfigureAwait(false))
        {
            lists[x.Id] = Named(x.Code, x.NameI18n);
        }

        foreach (var x in await db.Set<TimesheetClient>().AsNoTracking().Where(c => clients.Contains(c.Id)).Select(c => new { c.Id, c.Code, c.NameI18n }).ToListAsync(ct).ConfigureAwait(false))
        {
            lists[x.Id] = Named(x.Code, x.NameI18n);
        }

        foreach (var x in await db.Set<TimesheetProjectTask>().AsNoTracking().Where(t => tasks.Contains(t.Id)).Select(t => new { t.Id, t.Code, t.NameI18n }).ToListAsync(ct).ConfigureAwait(false))
        {
            lists[x.Id] = Named(x.Code, x.NameI18n);
        }

        return new EntryNames(await data.PeopleAsync([.. page.Select(r => r.EmploymentId)], action, ct).ConfigureAwait(false), lists);
    }

    private static Label Named(string code, JsonDocument names) => new(code, names.RootElement.Clone(), TimesheetData.Text(names));

    /// <summary>The names of the lines: a client or project in every language, a person as the caller may see them.</summary>
    private async Task<Dictionary<Guid, (string? Code, object? Name, string? Text)>> GroupNamesAsync(string by, List<Line> page, string action, CancellationToken ct)
    {
        var ids = page.Where(l => l.Id is not null).Select(l => l.Id!.Value).Distinct().ToList();
        if (by == "person")
        {
            return (await data.PeopleAsync(ids, action, ct).ConfigureAwait(false)).ToDictionary(p => p.Key, p => ((string?)p.Value.No, (object?)p.Value.Name, p.Value.Name));
        }

        var rows = by == "client"
            ? await db.Set<TimesheetClient>().AsNoTracking().Where(c => ids.Contains(c.Id)).Select(c => new { c.Id, c.Code, c.NameI18n }).ToListAsync(ct).ConfigureAwait(false)
            : await db.Set<TimesheetProject>().AsNoTracking().Where(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.Code, p.NameI18n }).ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => ((string?)r.Code, (object?)r.NameI18n.RootElement.Clone(), (string?)TimesheetData.Text(r.NameI18n)));
    }
}

/// <summary>
/// One timesheet report as an exportable list (slice S1.90, FR-HRM-ATT-22): the export engine asks as the person who wants the file, so the report's permission and data scope apply as on screen.
/// A filter the report refuses ends the export with the reason, never as an empty file.
/// </summary>
internal sealed class TimesheetReportExportReader(IServiceProvider services, string reportCode) : IExportRowReader
{
    private static readonly Dictionary<string, string[]> Columns = new(StringComparer.Ordinal)
    {
        [TimesheetReportCodes.Hours] = ["code", "name", "period", "minutes", "hours", "billableMinutes", "billableHours", "billableShare"],
        [TimesheetReportCodes.Entries] = ["date", "employeeNo", "name", "clientCode", "client", "projectCode", "project", "taskCode", "task", "billable", "minutes", "hours", "note", "approved"],
    };

    public string Code => "hrm.rpt_att_timesheet_" + reportCode;

    public string ReadPermission => TimesheetPermissions.ReportsRead;

    public bool HoldsPay => false; // time only (D-43, R-2730)

    /// <summary>The filter knows <c>companyId</c> (R-2570).</summary>
    public bool LimitsToCompany => true;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn Column, string Access)>>([.. Columns[reportCode].Select(c => (new ExportColumn(c, c, null, false), "visible"))]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filter = (query.Filter.ValueKind == JsonValueKind.Object ? JsonSerializer.Deserialize<TimesheetReportQuery>(query.Filter.GetRawText(), Options) : null)
            ?? new TimesheetReportQuery(null, null, null, null, null, null, null, null, null, null, null, null);
        var offset = int.TryParse(after, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var o) ? o : 0;
        var page = await services.GetRequiredService<ITimesheetReportService>().ReadRowsAsync(reportCode, filter, offset, limit, cancellationToken).ConfigureAwait(false);
        return page.Refusal is { } refusal
            ? throw new ExportReaderRefusalException(refusal)
            : new ExportPage([.. page.Rows], page.Next?.ToString(System.Globalization.CultureInfo.InvariantCulture), []);
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
