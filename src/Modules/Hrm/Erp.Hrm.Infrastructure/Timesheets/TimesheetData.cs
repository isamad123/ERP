using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Timesheets;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Positions;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Timesheets;

/// <summary>A project with its client's name and its tasks, as a week shows it.</summary>
internal sealed record TimesheetProjectView(TimesheetProject Project, TimesheetClient? Client, bool MayBook, IReadOnlyList<TimesheetProjectTask> Tasks);

/// <summary>What the own page, the read of a sent week and the reports share (slice S1.90): the company's settings, the projects behind the entries, the attendance hours and the people's names.</summary>
internal sealed class TimesheetData(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    AttendanceSettingReader settings)
{
    /// <summary>Statuses of a version that nobody but its person sees: not sent yet, or given up (R-2732).</summary>
    public static readonly string[] Private = ["draft", "cancelled"];

    public Task<bool> IsOnAsync(Guid companyId, CancellationToken ct) => settings.BoolAsync(HrmSettingKeys.HrmAttTimesheetsEnabled, companyId, ct);

    public async Task<(int? Day, int? Week)> LimitsAsync(Guid companyId, CancellationToken ct) => (
        TimesheetRules.Limit(await settings.IntAsync(HrmSettingKeys.HrmAttTimesheetMaxDayHours, companyId, 0, ct).ConfigureAwait(false)),
        TimesheetRules.Limit(await settings.IntAsync(HrmSettingKeys.HrmAttTimesheetMaxWeekHours, companyId, 0, ct).ConfigureAwait(false)));

    public async Task<DayOfWeek> FirstDayAsync(Guid companyId, CancellationToken ct) =>
        TimesheetRules.FirstDay(await settings.TextAsync(KernelSettingKeys.LocWeekFirstDay, companyId, ct).ConfigureAwait(false));

    /// <summary>The projects this employment may book on that are open in the week, and those already named by entries (whatever has become of them).</summary>
    public async Task<List<TimesheetProjectView>> ProjectsAsync(Employment employment, TimesheetWeek week, IReadOnlyCollection<Guid> named, CancellationToken ct)
    {
        var company = employment.CompanyId;
        var id = employment.Id;
        var rows = await db.Set<TimesheetProject>().AsNoTracking().Where(p => p.CompanyId == company)
            .Select(p => new { Project = p, Member = p.OpenTo == "everyone" || db.Set<TimesheetProjectMember>().Any(m => m.ProjectId == p.Id && m.EmploymentId == id) })
            .Where(x => named.Contains(x.Project.Id)
                || (x.Member && x.Project.IsActive && (x.Project.FirstDay == null || x.Project.FirstDay <= week.End) && (x.Project.LastDay == null || x.Project.LastDay >= week.Start)))
            .OrderBy(x => x.Project.Code).ToListAsync(ct).ConfigureAwait(false);
        return await WithListsAsync([.. rows.Select(x => (x.Project, x.Member))], ct).ConfigureAwait(false);
    }

    /// <summary>The named projects of entries somebody else reads: names only, the right to book plays no part.</summary>
    public async Task<List<TimesheetProjectView>> NamedAsync(IReadOnlyCollection<Guid> named, CancellationToken ct)
    {
        var rows = await db.Set<TimesheetProject>().AsNoTracking().Where(p => named.Contains(p.Id)).OrderBy(p => p.Code).ToListAsync(ct).ConfigureAwait(false);
        return await WithListsAsync([.. rows.Select(p => (p, false))], ct).ConfigureAwait(false);
    }

    private async Task<List<TimesheetProjectView>> WithListsAsync(List<(TimesheetProject Project, bool Member)> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Project.Id).ToList();
        var clientIds = rows.Where(r => r.Project.ClientId is not null).Select(r => r.Project.ClientId!.Value).Distinct().ToList();
        var clients = await db.Set<TimesheetClient>().AsNoTracking().Where(c => clientIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var tasks = (await db.Set<TimesheetProjectTask>().AsNoTracking().Where(t => ids.Contains(t.ProjectId)).OrderBy(t => t.Code).ToListAsync(ct).ConfigureAwait(false)).ToLookup(t => t.ProjectId);
        return [.. rows.Select(r => new TimesheetProjectView(r.Project, r.Project.ClientId is { } c ? clients.GetValueOrDefault(c) : null, r.Member, [.. tasks[r.Project.Id]]))];
    }

    public static object Body(TimesheetProjectView v) => new
    {
        id = v.Project.Id, code = v.Project.Code, name = v.Project.NameI18n.RootElement.Clone(), clientName = v.Client?.NameI18n.RootElement.Clone(),
        firstDay = v.Project.FirstDay, lastDay = v.Project.LastDay, billable = v.Project.BillableDefault, bookable = v.MayBook && v.Project.IsActive,
        tasks = v.Tasks.Select(t => new { id = t.Id, code = t.Code, name = t.NameI18n.RootElement.Clone(), open = t.IsActive }),
    };

    public async Task<List<TimesheetEntry>> EntriesAsync(Guid sheetId, CancellationToken ct) =>
        await db.Set<TimesheetEntry>().AsNoTracking().Where(e => e.TimesheetId == sheetId).OrderBy(e => e.WorkDate).ThenBy(e => e.Id).ToListAsync(ct).ConfigureAwait(false);

    public static object Body(TimesheetEntry e) => new { date = e.WorkDate, projectId = e.ProjectId, taskId = e.TaskId, billable = e.Billable, minutes = e.Minutes, note = e.Note };

    /// <summary>The worked minutes of the person's processed days, where the caller may read them (R-2731); null when they may not.</summary>
    public async Task<IReadOnlyDictionary<DateOnly, int>?> AttendanceAsync(Guid employmentId, TimesheetWeek week, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(AttendanceEnginePermissions.DaysRead, ct).ConfigureAwait(false))
        {
            return null;
        }

        var query = db.Set<AttendanceDay>().AsNoTracking().Where(d => d.EmploymentId == employmentId && d.WorkDate >= week.Start && d.WorkDate <= week.End && d.SupersededAt == null);
        query = await scope.ApplyAsync(query, AttendanceDayAccess.Scope, "read", new DbContextScopeSource(db), ct).ConfigureAwait(false);
        return await query.ToDictionaryAsync(d => d.WorkDate, d => d.WorkedMinutes, ct).ConfigureAwait(false);
    }

    /// <summary>Employee numbers, and names as the caller may see each person's (R-533, R-601), written to the access log.</summary>
    public async Task<Dictionary<Guid, (string No, string? Name)>> PeopleAsync(IReadOnlyCollection<Guid> employmentIds, string action, CancellationToken ct)
    {
        var ids = employmentIds.Distinct().ToList();
        var rows = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.EmployeeNo, e.PersonId }).ToListAsync(ct).ConfigureAwait(false);
        var cards = await new StrengthData(db, scope, fields, org, accessLog).CardsAsync([.. rows.Select(r => r.PersonId)], action, ct).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => (r.EmployeeNo, cards.GetValueOrDefault(r.PersonId)?.Name));
    }

    /// <summary>One name of a list entry for a file: English, else the first there is.</summary>
    public static string Text(JsonDocument names)
    {
        var all = names.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.Length > 0).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        return all.GetValueOrDefault("en") ?? all.Values.FirstOrDefault() ?? string.Empty;
    }
}
