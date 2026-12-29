using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// The tasks that repeat (G11; FR-HRM-TFA-08; R-3295 to R-3297). A rule is set up by a person who may make and assign tasks of the company, and everything it makes is
/// made and assigned by the ordinary services as that person (their rights, scope, field rules and numbering apply each time); nobody else changes their rule, and an
/// administrator of task templates may stop it.
/// </summary>
internal sealed class TaskRecurrenceService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    ITaskService tasks,
    EmploymentApplier applier) : ITaskRecurrenceService
{
    public const string Invalid = "errors.hrm.task_recurrence.invalid";
    public const string FrequencyInvalid = "errors.hrm.task_recurrence.frequency";
    public const string DatesInvalid = "errors.hrm.task_recurrence.dates";
    public const string TimeInvalid = "errors.hrm.task_recurrence.time";
    public const string Stopped = "errors.hrm.task_recurrence.stopped";
    public const string Stale = "errors.data.concurrency";

    private const int MaxAssigneeRows = 100;

    public async Task<PeopleResult> ListAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (companyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        var manager = await MayAsync(TaskPermissions.TemplatesManage, company, cancellationToken).ConfigureAwait(false);
        if (!manager && !await MayAsync(TaskPermissions.Assign, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await db.Set<TaskRecurrence>().AsNoTracking().Where(r => r.CompanyId == company && (manager || r.OwnerUserId == actor.UserId))
            .OrderBy(r => r.Status).ThenBy(r => r.TemplateCode).ThenBy(r => r.Id).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(Body) });
    }

    public async Task<PeopleResult> SaveAsync(Guid? id, TaskRecurrenceWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        TaskRecurrence? stored = null;
        if (id is { } one)
        {
            stored = await db.Set<TaskRecurrence>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == one, cancellationToken).ConfigureAwait(false);
            if (stored is null || stored.OwnerUserId != actor.UserId)
            {
                return PeopleResult.NotFound; // only the person it runs as changes it
            }

            if (stored.Status != "active")
            {
                return PeopleResult.Conflict(Stopped);
            }

            if (write.RowVersion is { } v && v != stored.RowVersion)
            {
                return PeopleResult.Conflict(Stale);
            }
        }

        if ((stored?.CompanyId ?? write.CompanyId) is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await MayAsync(TaskPermissions.Create, company, cancellationToken).ConfigureAwait(false)
            || !await MayAsync(TaskPermissions.Assign, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var weekdays = (write.Weekdays ?? []).Distinct().Order().ToList();
        if (write.Frequency is not { } frequency || !TaskRecurrenceRules.Frequencies.Contains(frequency)
            || (frequency == TaskRecurrenceRules.Weekly && (weekdays.Count == 0 || weekdays.Any(d => d is < 0 or > 6)))
            || (frequency == TaskRecurrenceRules.Monthly && write.MonthDay is not (>= 1 and <= 31)))
        {
            errors["frequency"] = [FrequencyInvalid];
        }

        if (write.StartsOn is not { } startsOn || (write.EndsOn is { } end && end < startsOn) || write.DueAfterDays is not (>= 0 and <= 366))
        {
            errors["startsOn"] = [DatesInvalid];
        }

        if (TaskRecurrenceRules.Time(write.DueTime) is null)
        {
            errors["dueTime"] = [TimeInvalid];
        }

        var assignees = write.Assignees ?? [];
        if (assignees.Count is 0 or > MaxAssigneeRows)
        {
            errors["assignees"] = [TaskService.AssigneesRequired];
        }

        if (string.IsNullOrWhiteSpace(write.TemplateCode))
        {
            errors["templateCode"] = [TaskService.TemplateUnknown];
        }

        if (write.ReviewerRule is not ("line_manager" or "assigner"))
        {
            errors["reviewerRule"] = [TaskSetupService.ReviewerRuleInvalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var today = await applier.TodayAsync(company, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var candidate = new TaskRecurrence
        {
            CompanyId = company,
            TemplateCode = write.TemplateCode!.Trim(),
            Assignees = Doc(assignees),
            Frequency = write.Frequency!,
            Weekdays = Doc(write.Frequency == TaskRecurrenceRules.Weekly ? weekdays : []),
            MonthDay = write.Frequency == TaskRecurrenceRules.Monthly ? write.MonthDay : null,
            StartsOn = write.StartsOn!.Value,
            EndsOn = write.EndsOn,
            DueAfterDays = write.DueAfterDays!.Value,
            DueTime = write.DueTime!,
            ReviewerRule = write.ReviewerRule!,
            AssignedSiteId = write.AssignedSiteId,
            CustomValues = write.Custom is { ValueKind: JsonValueKind.Object } c ? JsonDocument.Parse(c.GetRawText()) : JsonDocument.Parse("{}"),
        };

        // What the job would do, tried now with the caller's rights and thrown away: a refusal (template, scope, required field, assigned place) is told while saving.
        var refused = await DryRunAsync(candidate, today, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
        {
            return refused;
        }

        var from = stored?.LastOccurrenceOn is { } last && last >= today ? last.AddDays(1) : candidate.StartsOn > today ? candidate.StartsOn : today;
        var next = TaskRecurrenceRules.Next(candidate.Frequency, Weekdays(candidate), candidate.MonthDay, from, candidate.EndsOn);
        var now = clock.UtcNow;
        db.ChangeTracker.Clear();
        TaskRecurrence row;
        if (stored is null)
        {
            row = candidate;
            row.Id = Guid.CreateVersion7(now);
            row.OwnerUserId = actor.UserId;
            row.Status = "active";
            row.CreatedAt = now;
            row.CreatedBy = actor.UserId;
            row.UpdatedAt = now;
            row.UpdatedBy = actor.UserId;
            row.NextOn = next;
            db.Add(row);
        }
        else
        {
            row = await db.Set<TaskRecurrence>().FirstAsync(r => r.Id == stored.Id, cancellationToken).ConfigureAwait(false);
            row.TemplateCode = candidate.TemplateCode;
            row.Assignees = candidate.Assignees;
            row.Frequency = candidate.Frequency;
            row.Weekdays = candidate.Weekdays;
            row.MonthDay = candidate.MonthDay;
            row.StartsOn = candidate.StartsOn;
            row.EndsOn = candidate.EndsOn;
            row.DueAfterDays = candidate.DueAfterDays;
            row.DueTime = candidate.DueTime;
            row.ReviewerRule = candidate.ReviewerRule;
            row.AssignedSiteId = candidate.AssignedSiteId;
            row.CustomValues = candidate.CustomValues;
            row.NextOn = next;
            row.LastError = null;
            EmploymentApplier.Bump(row, now, actor.UserId);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(stored is null ? PeopleOutcome.Created : PeopleOutcome.Done, Body: Body(row));
    }

    public async Task<PeopleResult> StopAsync(Guid id, TaskRecurrenceStop request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var row = await db.Set<TaskRecurrence>().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        // The right is asked for the rule's company: the person it runs as needs the right to assign there, anybody else the right to manage templates (R-2288).
        if (!await MayAsync(TaskPermissions.TemplatesManage, row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            if (row.OwnerUserId != actor.UserId)
            {
                return PeopleResult.NotFound;
            }

            if (!await MayAsync(TaskPermissions.Assign, row.CompanyId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }
        }

        if (row.Status != "active")
        {
            return PeopleResult.Conflict(Stopped);
        }

        if (request.RowVersion is { } v && v != row.RowVersion)
        {
            return PeopleResult.Conflict(Stale);
        }

        row.Status = "stopped";
        row.NextOn = null;
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: Body(row));
    }

    public async Task RunAsync(Guid recurrenceId, DateOnly day, CancellationToken cancellationToken)
    {
        var rule = await db.Set<TaskRecurrence>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == recurrenceId, cancellationToken).ConfigureAwait(false);
        if (rule is null || rule.Status != "active" || rule.OwnerUserId != actor.UserId
            || await db.Set<TaskRecurrenceRun>().AsNoTracking().AnyAsync(x => x.RecurrenceId == recurrenceId && x.OccurrenceOn == day, cancellationToken).ConfigureAwait(false))
        {
            return; // stopped, another person's, or this day is done
        }

        string? error = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var (refused, taskId) = await MakeAsync(rule, day, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                error = KeyOf(refused);
                return; // the transaction is rolled back: no half task
            }

            await RecordAsync(rule.Id, rule.CompanyId, day, taskId, null, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (error is not null)
        {
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await RecordAsync(rule.Id, rule.CompanyId, day, null, error, cancellationToken).ConfigureAwait(false);
                TaskNoticeWriter.RepeatFailed(db, rule, clock.UtcNow, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ shared

    private async Task RecordAsync(Guid recurrence, Guid company, DateOnly day, Guid? taskId, string? error, CancellationToken ct)
    {
        var now = clock.UtcNow;
        db.ChangeTracker.Clear();
        db.Add(new TaskRecurrenceRun
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = company,
            RecurrenceId = recurrence,
            OccurrenceOn = day,
            TaskId = taskId,
            ErrorKey = error,
            CreatedAt = now,
            CreatedBy = actor.UserId,
        });
        var row = await db.Set<TaskRecurrence>().FirstAsync(r => r.Id == recurrence, ct).ConfigureAwait(false);
        row.LastError = error;
        EmploymentApplier.Bump(row, now, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task<PeopleResult?> DryRunAsync(TaskRecurrence rule, DateOnly day, CancellationToken ct)
    {
        PeopleResult? refused = null;
        var strategy = db.Database.CreateExecutionStrategy();
        using (HrmImportMode.Checking(true))
        {
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                (refused, _) = await MakeAsync(rule, day, ct).ConfigureAwait(false);
                await tx.RollbackAsync(ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        db.ChangeTracker.Clear();
        return refused;
    }

    /// <summary>Makes and assigns the task of <paramref name="day"/> in the open transaction, through the ordinary services.</summary>
    private async Task<(PeopleResult? Refusal, Guid? TaskId)> MakeAsync(TaskRecurrence rule, DateOnly day, CancellationToken ct)
    {
        var zone = await applier.ZoneAsync(rule.CompanyId, ct).ConfigureAwait(false);
        var local = DateTime.SpecifyKind(day.AddDays(rule.DueAfterDays).ToDateTime(TaskRecurrenceRules.Time(rule.DueTime)!.Value), DateTimeKind.Unspecified);
        var dueAt = new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
        var write = new TaskWrite(rule.CompanyId, null, rule.TemplateCode, null, null, null, null, null, day, dueAt, null, null, null, null, rule.ReviewerRule, null, null, null, null, null,
            rule.AssignedSiteId is { } site ? new TaskPlaceWrite(site, null, null, null) : null, null, null, rule.CustomValues.RootElement.Clone(), null);
        var made = await tasks.CreateAsync(write, ct).ConfigureAwait(false);
        if (made.Outcome != PeopleOutcome.Created || made.Body is not JsonObject body)
        {
            return (made, null);
        }

        var id = body["id"]!.GetValue<Guid>();
        var people = JsonSerializer.Deserialize<List<TaskAssigneeWrite>>(rule.Assignees.RootElement.GetRawText(), JsonSerializerOptions.Web)!;
        var assigned = await tasks.AssignAsync(id, new TaskAssignment(people, null), ct).ConfigureAwait(false);
        return assigned.Outcome == PeopleOutcome.Done ? (null, id) : (assigned, null);
    }

    /// <summary>The first key of a refusal: the field's when the answer is a form's.</summary>
    private static string KeyOf(PeopleResult refused) => refused.FieldErrors?.Values.FirstOrDefault()?.FirstOrDefault() ?? refused.Error ?? Invalid;

    private async Task<bool> MayAsync(string permission, Guid company, CancellationToken ct) =>
        await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false) && await caller.CoversCompanyAsync(permission, company, ct).ConfigureAwait(false);

    internal static IReadOnlyList<int> Weekdays(TaskRecurrence rule) => JsonSerializer.Deserialize<List<int>>(rule.Weekdays.RootElement.GetRawText()) ?? [];

    private static JsonDocument Doc(object value) => JsonDocument.Parse(JsonSerializer.Serialize(value, JsonSerializerOptions.Web));

    private object Body(TaskRecurrence r) => new
    {
        id = r.Id,
        companyId = r.CompanyId,
        templateCode = r.TemplateCode,
        assignees = r.Assignees.RootElement,
        frequency = r.Frequency,
        weekdays = r.Weekdays.RootElement,
        monthDay = r.MonthDay,
        startsOn = r.StartsOn,
        endsOn = r.EndsOn,
        dueAfterDays = r.DueAfterDays,
        dueTime = r.DueTime,
        reviewerRule = r.ReviewerRule,
        assignedSiteId = r.AssignedSiteId,
        custom = r.CustomValues.RootElement,
        status = r.Status,
        nextOn = r.NextOn,
        lastOccurrenceOn = r.LastOccurrenceOn,
        lastError = r.LastError,
        mine = r.OwnerUserId == actor.UserId,
        rowVersion = r.RowVersion,
    };
}
