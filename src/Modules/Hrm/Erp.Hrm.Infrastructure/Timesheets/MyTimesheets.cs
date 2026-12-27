using System.Text.Json;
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
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Timesheets;

/// <summary>
/// The caller's own weeks of project hours (slice S1.90, FR-HRM-ATT-22, FR-XM-05, R-2723 to R-2729, R-2737). The employment is always one of the signed-in person's own; nothing here takes
/// hours for somebody else. All changes of a person's weeks are made one after the other (an advisory lock per employment), so a week, its version and its first and last day are decided once.
/// A sent week is not touched; an approved one is corrected by its next version.
/// </summary>
internal sealed class MyTimesheets(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    EmploymentApplier applier,
    IWorkflowService workflow,
    TimesheetData data) : IMyTimesheets
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    private static PeopleResult UnknownDay => PeopleResult.Fields(new Dictionary<string, string[]> { ["day"] = [TimesheetRules.DayInvalid] });

    public async Task<PeopleResult> GetAsync(DateOnly day, Guid? employmentId, CancellationToken cancellationToken)
    {
        var (own, refusal) = await OwnAsync(employmentId, cancellationToken).ConfigureAwait(false);
        return own is null ? refusal! : !TimesheetRules.Known(day) ? UnknownDay : new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(own, day, cancellationToken).ConfigureAwait(false));
    }

    public Task<PeopleResult> SaveAsync(DateOnly day, TimesheetWrite input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        return WorkAsync(day, input.EmploymentId, async (own, week, versions) =>
        {
            var ct = cancellationToken;
            var open = versions.FirstOrDefault(v => v.Status is "draft" or "submitted");
            var approved = versions.FirstOrDefault(v => v.Status == "approved");
            if (open?.Status == "submitted")
            {
                return PeopleResult.Conflict(TimesheetRules.Waiting);
            }

            if (open is null && approved is not null)
            {
                return PeopleResult.Conflict(TimesheetRules.Locked);
            }

            if (open?.RowVersion != input.RowVersion)
            {
                return PeopleResult.Conflict(PersonService.Concurrency); // also when the week was opened in another window meanwhile
            }

            var stored = open is null ? [] : await db.Set<TimesheetEntry>().Where(e => e.TimesheetId == open.Id).ToListAsync(ct).ConfigureAwait(false);
            var before = approved is null ? [] : await data.EntriesAsync(approved.Id, ct).ConfigureAwait(false);
            var entries = input.Entries ?? [];
            var now = clock.UtcNow;
            var frame = await FrameAsync(own, week, entries, stored, before, input.Submit, approved is not null, now, ct).ConfigureAwait(false);
            if (TimesheetRules.Check(entries, frame) is { Count: > 0 } errors)
            {
                return PeopleResult.Fields(errors);
            }

            if (open is null)
            {
                open = New(own, week, 1, null, null, now);
                db.Add(open);
            }
            else
            {
                EmploymentApplier.Bump(open, now, actor.UserId);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false); // the week first: its entries point at it
            Apply(open, stored, entries, now);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (input.Submit)
            {
                await SendAsync(open, own, entries, now, ct).ConfigureAwait(false);
            }

            return await DoneAsync(own, day, ct).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<PeopleResult> CorrectAsync(DateOnly day, TimesheetCorrection input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        return WorkAsync(day, input.EmploymentId, async (own, week, versions) =>
        {
            var reason = input.Reason?.Trim();
            if (string.IsNullOrEmpty(reason) || reason.Length > TimesheetRules.TextLength)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [string.IsNullOrEmpty(reason) ? TimesheetRules.Required : TimesheetRules.TextTooLong] });
            }

            if (versions.Exists(v => v.Status is "draft" or "submitted"))
            {
                return PeopleResult.Conflict(TimesheetRules.CorrectionOpen);
            }

            if (versions.Find(v => v.Status == "approved") is not { } approved)
            {
                return PeopleResult.Conflict(TimesheetRules.NotApproved);
            }

            var now = clock.UtcNow;
            var next = New(own, week, versions.Max(v => v.VersionNo) + 1, approved.Id, reason, now);
            db.Add(next);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var e in await data.EntriesAsync(approved.Id, cancellationToken).ConfigureAwait(false))
            {
                db.Add(Entry(next, new TimesheetKey(e.WorkDate, e.ProjectId, e.TaskId, e.Billable), e.Minutes, e.Note, now));
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return await DoneAsync(own, day, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<PeopleResult> GiveUpAsync(DateOnly day, Guid? employmentId, CancellationToken cancellationToken) =>
        WorkAsync(day, employmentId, async (own, _, versions) =>
        {
            if (versions.Find(v => v.Status is "draft" or "submitted") is not { VersionNo: > 1 } open)
            {
                return PeopleResult.Conflict(TimesheetRules.NotCorrection);
            }

            if (open.Status == "submitted" || open.WorkflowInstanceId is not null)
            {
                return PeopleResult.Conflict(TimesheetRules.UseWithdraw); // the request is still open: it is withdrawn first
            }

            open.Status = "cancelled";
            EmploymentApplier.Bump(open, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return await DoneAsync(own, day, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    // ------------------------------------------------------------------ the person and their week

    /// <summary>One of the caller's own current employments: the one named, else the main one. Another person's is "not found", whatever the grant's data scope says (R-2723).</summary>
    private async Task<(Employment? Own, PeopleResult? Refusal)> OwnAsync(Guid? employmentId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(TimesheetPermissions.Create, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).OrderByDescending(e => e.IsPrimary).ThenBy(e => e.EmployeeNo)
            .ToListAsync(ct).ConfigureAwait(false);
        var found = employmentId is { } named ? own.Find(e => e.Id == named) : own.FirstOrDefault();
        if (found is null)
        {
            return (null, employmentId is null ? PeopleResult.Conflict(TimesheetRules.NoEmployment) : PeopleResult.NotFound);
        }

        return await scope.AllowsAsync(new Timesheet { CompanyId = found.CompanyId, EmploymentId = found.Id }, TimesheetAccess.Scope, "create", new DbContextScopeSource(db), ct).ConfigureAwait(false)
            ? (found, null)
            : (null, PeopleResult.NotFound);
    }

    /// <summary>The week of the day and every version of it, newest first. Weeks are at most seven days, so only those near the day matter.</summary>
    private async Task<(TimesheetWeek Week, List<Timesheet> Versions)> WeekAsync(Employment own, DateOnly day, bool track, CancellationToken ct)
    {
        var (from, to) = (day.AddDays(-6), day.AddDays(6));
        var query = db.Set<Timesheet>().Where(t => t.EmploymentId == own.Id && t.WeekEnd >= from && t.WeekStart <= to).OrderByDescending(t => t.VersionNo);
        var near = await (track ? query : query.AsNoTracking()).ToListAsync(ct).ConfigureAwait(false);
        var week = TimesheetRules.WeekOf(day, await data.FirstDayAsync(own.CompanyId, ct).ConfigureAwait(false), near.Select(t => new TimesheetWeek(t.WeekStart, t.WeekEnd)));
        return (week, near.FindAll(t => t.WeekStart == week.Start));
    }

    private async Task<TimesheetFrame> FrameAsync(
        Employment own, TimesheetWeek week, IReadOnlyList<TimesheetEntryInput?> entries, List<TimesheetEntry> stored, List<TimesheetEntry> before, bool submit, bool correction, DateTimeOffset now, CancellationToken ct)
    {
        var named = entries.Where(e => e?.ProjectId is not null).Select(e => e!.ProjectId!.Value).Distinct().Take(TimesheetRules.MostEntries).ToList();
        var projects = await data.ProjectsAsync(own, week, named, ct).ConfigureAwait(false);
        var (dayLimit, weekLimit) = await data.LimitsAsync(own.CompanyId, ct).ConfigureAwait(false);
        return new TimesheetFrame(
            week, own.JoiningDate, own.SeparationDate, await applier.TodayAsync(own.CompanyId, now, ct).ConfigureAwait(false), dayLimit, weekLimit, submit, correction,
            projects.ToDictionary(p => p.Project.Id, p => new TimesheetProjectFacts(p.Project.IsActive, p.Project.FirstDay, p.Project.LastDay, p.MayBook, p.Tasks.ToDictionary(t => t.Id, t => t.IsActive))),
            Places(stored).Concat(Places(before)).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Max(p => p.Value)), before.GroupBy(e => e.WorkDate).ToDictionary(g => g.Key, g => g.Sum(e => e.Minutes)));

        static Dictionary<TimesheetPlace, int> Places(List<TimesheetEntry> version) =>
            version.GroupBy(e => new TimesheetPlace(e.WorkDate, e.ProjectId, e.TaskId)).ToDictionary(g => g.Key, g => g.Sum(e => e.Minutes));
    }

    private static TimesheetKey KeyOf(TimesheetEntry e) => new(e.WorkDate, e.ProjectId, e.TaskId, e.Billable);

    private Timesheet New(Employment own, TimesheetWeek week, int version, Guid? previous, string? reason, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now), CompanyId = own.CompanyId, EmploymentId = own.Id, WeekStart = week.Start, WeekEnd = week.End, VersionNo = version, PreviousId = previous, CorrectionReason = reason,
        Status = "draft", CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
    };

    private TimesheetEntry Entry(Timesheet sheet, TimesheetKey key, int minutes, string? note, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now), CompanyId = sheet.CompanyId, TimesheetId = sheet.Id, EmploymentId = sheet.EmploymentId, WorkDate = key.Date, ProjectId = key.ProjectId, TaskId = key.TaskId,
        Billable = key.Billable, Minutes = minutes, Note = note, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
    };

    /// <summary>Puts the week as entered in place of what is stored: only what changed is written, so the change log shows what the person changed.</summary>
    private void Apply(Timesheet sheet, List<TimesheetEntry> stored, IReadOnlyList<TimesheetEntryInput> entries, DateTimeOffset now)
    {
        var left = stored.ToDictionary(KeyOf);
        foreach (var e in entries)
        {
            var key = new TimesheetKey(e.Date!.Value, e.ProjectId!.Value, e.TaskId, e.Billable == true);
            var note = string.IsNullOrWhiteSpace(e.Note) ? null : e.Note.Trim();
            if (!left.Remove(key, out var row))
            {
                db.Add(Entry(sheet, key, e.Minutes!.Value, note, now));
            }
            else if (row.Minutes != e.Minutes || row.Note != note)
            {
                row.Minutes = e.Minutes!.Value;
                row.Note = note;
                EmploymentApplier.Bump(row, now, actor.UserId);
            }
        }

        db.RemoveRange(left.Values);
    }

    private async Task SendAsync(Timesheet sheet, Employment own, IReadOnlyList<TimesheetEntryInput> entries, DateTimeOffset now, CancellationToken ct)
    {
        sheet.Status = "submitted";
        sheet.SubmittedAt = now;
        sheet.ReturnNote = null;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(own.CompanyId.ToString()),
            ["employee"] = JsonSerializer.SerializeToElement(actor.UserId.ToString()),
            ["employment"] = JsonSerializer.SerializeToElement(own.Id.ToString()), // the manager step follows the person's employment (R-305)
            ["employee_no"] = JsonSerializer.SerializeToElement(own.EmployeeNo),
            ["week_start"] = JsonSerializer.SerializeToElement(sheet.WeekStart),
            ["week_end"] = JsonSerializer.SerializeToElement(sheet.WeekEnd),
            ["hours"] = JsonSerializer.SerializeToElement(TimesheetRules.Hours(entries.Sum(e => (long)e.Minutes!.Value))),
            ["correction"] = JsonSerializer.SerializeToElement(sheet.VersionNo > 1),
        };
        var transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        var started = sheet.WorkflowInstanceId is null
            ? await workflow.StartAsync(new WorkflowStartRequest(TimesheetEvents.DocumentType, sheet.Id, own.CompanyId, [actor.UserId], values), transaction, ct).ConfigureAwait(false)
            : await workflow.ResubmitAsync(TimesheetEvents.DocumentType, sheet.Id, values, transaction, ct).ConfigureAwait(false);
        sheet.WorkflowInstanceId = started.InstanceId;
        sheet.RowVersion++;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ the answer

    private async Task<PeopleResult> DoneAsync(Employment own, DateOnly day, CancellationToken ct) =>
        new(PeopleOutcome.Done, Body: await ViewAsync(own, day, ct).ConfigureAwait(false));

    private async Task<object> ViewAsync(Employment own, DateOnly day, CancellationToken ct)
    {
        var others = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).OrderByDescending(e => e.IsPrimary).ThenBy(e => e.EmployeeNo) // the first is the one OwnAsync takes (R-2799)
            .Select(e => new { id = e.Id, employeeNo = e.EmployeeNo, companyId = e.CompanyId }).ToListAsync(ct).ConfigureAwait(false);
        var (week, versions) = await WeekAsync(own, day, track: false, ct).ConfigureAwait(false);
        var on = await data.IsOnAsync(own.CompanyId, ct).ConfigureAwait(false);
        var sheet = versions.Find(v => v.Status is "draft" or "submitted") ?? versions.Find(v => v.Status == "approved");
        var entries = sheet is null ? [] : await data.EntriesAsync(sheet.Id, ct).ConfigureAwait(false);
        var before = sheet?.PreviousId is { } previous && sheet.Status is "draft" or "submitted" ? await data.EntriesAsync(sheet!.PreviousId!.Value, ct).ConfigureAwait(false) : null;
        var projects = await data.ProjectsAsync(own, week, [.. entries.Concat(before ?? []).Select(e => e.ProjectId).Distinct()], ct).ConfigureAwait(false);
        var attendance = await data.AttendanceAsync(own.Id, week, ct).ConfigureAwait(false);
        var (dayLimit, weekLimit) = await data.LimitsAsync(own.CompanyId, ct).ConfigureAwait(false);
        var days = new List<object>();
        for (var d = week.Start; d <= week.End; d = d.AddDays(1))
        {
            days.Add(new { date = d, open = d >= own.JoiningDate && (own.SeparationDate is null || d <= own.SeparationDate), attendanceMinutes = attendance is not null && attendance.TryGetValue(d, out var m) ? m : (int?)null });
        }

        return new
        {
            enabled = on, employmentId = own.Id, companyId = own.CompanyId, employments = others, weekStart = week.Start, weekEnd = week.End,
            today = await applier.TodayAsync(own.CompanyId, clock.UtcNow, ct).ConfigureAwait(false), days, attendanceShown = attendance is not null,
            limits = new { dayMinutes = dayLimit, weekMinutes = weekLimit },
            sheet = sheet is null ? null : new
            {
                id = sheet.Id, versionNo = sheet.VersionNo, status = sheet.Status, rowVersion = sheet.RowVersion, correctionReason = sheet.CorrectionReason, returnNote = sheet.ReturnNote,
                submittedAt = sheet.SubmittedAt, approvedAt = sheet.ApprovedAt, instanceId = sheet.Status is "draft" or "submitted" ? sheet.WorkflowInstanceId : null,
                entries = entries.Select(TimesheetData.Body),
            },
            before = before?.Select(TimesheetData.Body),
            projects = projects.Select(TimesheetData.Body),
            versions = versions.Where(v => v.Status != "cancelled").Select(v => new { id = v.Id, versionNo = v.VersionNo, status = v.Status }),
        };
    }

    // ------------------------------------------------------------------ one change at a time

    private async Task<PeopleResult> WorkAsync(DateOnly day, Guid? employmentId, Func<Employment, TimesheetWeek, List<Timesheet>, Task<PeopleResult>> work, CancellationToken ct)
    {
        var (own, refusal) = await OwnAsync(employmentId, ct).ConfigureAwait(false);
        if (own is null)
        {
            return refusal!;
        }

        if (!await data.IsOnAsync(own.CompanyId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(TimesheetRules.Off);
        }

        if (!TimesheetRules.Known(day))
        {
            return UnknownDay;
        }

        try
        {
            var result = PeopleResult.NotFound;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.timesheet:" + own.Id.ToString("D")}, 0))", ct).ConfigureAwait(false);
                var (week, versions) = await WeekAsync(own, day, track: true, ct).ConfigureAwait(false);
                result = await work(own, week, versions).ConfigureAwait(false);
                if (result.Outcome == PeopleOutcome.Done)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            return result;
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }
}
