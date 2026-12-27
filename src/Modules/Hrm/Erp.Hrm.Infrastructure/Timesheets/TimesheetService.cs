using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Timesheets;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Timesheets;

/// <summary>
/// Sent weeks as others read them, and who may book on a project (slice S1.90, FR-HRM-ATT-22, R-2722, R-2732). A version that was not sent, or a correction that was given up, is shown to its
/// person only: everybody else gets "not found", HR included. A sent week is read by its person, by whoever has it to decide, and with <c>hrm.timesheets.read</c> inside the grant's data scope.
/// </summary>
internal sealed class TimesheetService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IWorkflowQueries approvals,
    TimesheetData data) : ITimesheetService
{
    private const int MostListed = 200;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(TimesheetListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TimesheetPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await scope.ApplyAsync(db.Set<Timesheet>().AsNoTracking().Where(t => !TimesheetData.Private.Contains(t.Status)), TimesheetAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        rows = rows.Where(t => (query.CompanyId == null || t.CompanyId == query.CompanyId) && (query.EmploymentId == null || t.EmploymentId == query.EmploymentId)
            && (query.From == null || t.WeekEnd >= query.From) && (query.To == null || t.WeekStart <= query.To));
        rows = query.Status is { Length: > 0 } status ? rows.Where(t => t.Status == status) : rows.Where(t => t.Status != "superseded");
        var offset = Math.Max(0, query.Offset ?? 0);
        var total = await rows.CountAsync(ct).ConfigureAwait(false);
        var page = await rows.OrderByDescending(t => t.WeekStart).ThenBy(t => t.EmploymentId).ThenByDescending(t => t.VersionNo).Skip(offset).Take(Math.Clamp(query.Limit ?? 50, 1, MostListed))
            .Select(t => new
            {
                Sheet = t,
                Minutes = db.Set<TimesheetEntry>().Where(e => e.TimesheetId == t.Id).Sum(e => (int?)e.Minutes) ?? 0,
                Billable = db.Set<TimesheetEntry>().Where(e => e.TimesheetId == t.Id && e.Billable).Sum(e => (int?)e.Minutes) ?? 0,
            }).ToListAsync(ct).ConfigureAwait(false);
        var people = await data.PeopleAsync([.. page.Select(p => p.Sheet.EmploymentId)], "view", ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            total,
            offset,
            items = page.Select(p => new
            {
                id = p.Sheet.Id, employmentId = p.Sheet.EmploymentId, employeeNo = people[p.Sheet.EmploymentId].No, name = people[p.Sheet.EmploymentId].Name, weekStart = p.Sheet.WeekStart,
                weekEnd = p.Sheet.WeekEnd, versionNo = p.Sheet.VersionNo, status = p.Sheet.Status, submittedAt = p.Sheet.SubmittedAt, minutes = p.Minutes, billableMinutes = p.Billable,
            }),
        });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var sheet = await db.Set<Timesheet>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct).ConfigureAwait(false);
        if (sheet is null || !await MayReadAsync(sheet, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var week = new TimesheetWeek(sheet.WeekStart, sheet.WeekEnd);
        var entries = await data.EntriesAsync(id, ct).ConfigureAwait(false);
        var before = sheet.PreviousId is { } previous ? await data.EntriesAsync(previous, ct).ConfigureAwait(false) : null;
        var projects = await data.NamedAsync([.. entries.Concat(before ?? []).Select(e => e.ProjectId).Distinct()], ct).ConfigureAwait(false);
        var attendance = await data.AttendanceAsync(sheet.EmploymentId, week, ct).ConfigureAwait(false);
        var person = (await data.PeopleAsync([sheet.EmploymentId], "view", ct).ConfigureAwait(false))[sheet.EmploymentId];
        var days = new List<object>();
        for (var d = week.Start; d <= week.End; d = d.AddDays(1))
        {
            days.Add(new { date = d, open = true, attendanceMinutes = attendance is not null && attendance.TryGetValue(d, out var m) ? m : (int?)null });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = sheet.EmploymentId, employeeNo = person.No, name = person.Name, weekStart = week.Start, weekEnd = week.End, days, attendanceShown = attendance is not null,
            sheet = new
            {
                id = sheet.Id, versionNo = sheet.VersionNo, status = sheet.Status, correctionReason = sheet.CorrectionReason, submittedAt = sheet.SubmittedAt, approvedAt = sheet.ApprovedAt,
                entries = entries.Select(TimesheetData.Body),
            },
            before = before?.Select(TimesheetData.Body),
            projects = projects.Select(TimesheetData.Body),
        });
    }

    private async Task<bool> MayReadAsync(Timesheet sheet, CancellationToken ct)
    {
        if (await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == sheet.EmploymentId && e.UserRef == actor.UserId, ct).ConfigureAwait(false))
        {
            return await permissions.HasPermissionAsync(TimesheetPermissions.Read, ct).ConfigureAwait(false);
        }

        if (TimesheetData.Private.Contains(sheet.Status))
        {
            return false;
        }

        return (await permissions.HasPermissionAsync(TimesheetPermissions.Read, ct).ConfigureAwait(false) && await scope.AllowsAsync(sheet, TimesheetAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            || (sheet.Status == "submitted"
                && (await approvals.OpenApprovalsOfAsync(actor.UserId, null, ct).ConfigureAwait(false)).TasksToDecide.Any(t => t.DocumentType == TimesheetEvents.DocumentType && t.DocumentId == sheet.Id));
    }

    // ------------------------------------------------------------------ who may book on a project

    public async Task<PeopleResult> MembersAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = await db.Set<TimesheetProject>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken).ConfigureAwait(false);
        if (!await permissions.HasPermissionAsync(TimesheetPermissions.ProjectsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return project is null || !await scope.AllowsAsync(project, TimesheetProjectAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false)
            ? PeopleResult.NotFound
            : await MembersBodyAsync(project, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SetMembersAsync(Guid projectId, TimesheetMembersWrite input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TimesheetPermissions.ProjectsUpdate, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var ids = (input.EmploymentIds ?? []).Distinct().ToList();
        if (ids.Count > TimesheetRules.MostMembers)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentIds"] = [TimesheetRules.MembersTooMany] });
        }

        var result = PeopleResult.NotFound;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var project = (await db.Set<TimesheetProject>().FromSqlInterpolated($"select * from hrm.timesheet_projects where id = {projectId} for update").ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
            if (project is null || !await scope.AllowsAsync(project, TimesheetProjectAccess.Scope, "update", Source, ct).ConfigureAwait(false))
            {
                result = PeopleResult.NotFound;
                return;
            }

            if (input.RowVersion != project.RowVersion)
            {
                result = PeopleResult.Conflict(PersonService.Concurrency);
                return;
            }

            var members = await db.Set<TimesheetProjectMember>().Where(m => m.ProjectId == projectId).ToListAsync(ct).ConfigureAwait(false);
            var added = ids.Except(members.Select(m => m.EmploymentId)).ToList();
            if (await db.Set<Employment>().AsNoTracking().CountAsync(e => added.Contains(e.Id) && e.CompanyId == project.CompanyId && e.Status != "separated", ct).ConfigureAwait(false) != added.Count)
            {
                result = PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentIds"] = [TimesheetRules.MemberUnknown] });
                return;
            }

            var now = clock.UtcNow;
            db.RemoveRange(members.Where(m => !ids.Contains(m.EmploymentId)));
            foreach (var id in added)
            {
                db.Add(new TimesheetProjectMember
                {
                    Id = Guid.CreateVersion7(now), CompanyId = project.CompanyId, ProjectId = projectId, EmploymentId = id, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                });
            }

            EmploymentApplier.Bump(project, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            result = await MembersBodyAsync(project, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return result;
    }

    private async Task<PeopleResult> MembersBodyAsync(TimesheetProject project, CancellationToken ct)
    {
        var ids = await db.Set<TimesheetProjectMember>().AsNoTracking().Where(m => m.ProjectId == project.Id).Select(m => m.EmploymentId).ToListAsync(ct).ConfigureAwait(false);
        var people = await data.PeopleAsync(ids, "view", ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            projectId = project.Id, rowVersion = project.RowVersion,
            people = people.OrderBy(p => p.Value.No, StringComparer.Ordinal).Select(p => new { employmentId = p.Key, employeeNo = p.Value.No, name = p.Value.Name }),
        });
    }
}
