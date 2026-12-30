using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// Assignment (slice S1.67a Build item 2; FR-HRM-TFA-02, -09 to -11, -13, -14, -69; R-1003, R-1004): one employee, several, the direct team of a manager or a department, expanded
/// to its current members when assigned (a frozen list); every person within the caller's scope of <c>hrm.tasks.assign</c>; a company the caller does not work for only
/// with <c>hrm.tasks.assign_cross_entity</c> and when that company accepts it (<c>hrm.tfa.cross_entity_allowed</c>). Warnings about approved leave, rest days and
/// workload are advice, never a block. Several people in <c>each</c> mode make a group with one instance per person.
/// </summary>
internal sealed partial class TaskService
{
    public const string AssigneesRequired = "errors.hrm.task.assignees_required";
    public const string AssigneeInvalid = "errors.hrm.task.assignee_invalid";
    public const string OutOfScope = "errors.hrm.task.assignee_out_of_scope";
    public const string FieldDutyOwnRefused = "errors.hrm.field_duty.own";
    public const string CrossEntityRefused = "errors.hrm.task.cross_entity_refused";
    public const string DueRequired = "errors.hrm.task.due_required";
    public const string ReviewerIsAssignee = "errors.hrm.task.reviewer_is_assignee";
    public const string TooManyAssignees = "errors.hrm.task.too_many_assignees";
    public const string NotAssigned = "errors.hrm.task.not_an_assignee";
    public const string NotOpen = "errors.hrm.task.not_open";
    public const string ReasonRequired = TaskStateMachine.ReasonRequired;

    private const int MaxAssignees = 500;
    private const int MaxWarningDays = 31;
    private static readonly string[] AssigneeKinds = ["employee", "team", "department"];

    public async Task<PeopleResult> CheckAssignmentAsync(Guid id, TaskAssignment assignment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var task = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (task is null || !await CanReadAsync(task, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var people = await ExpandAsync(task, assignment, cancellationToken).ConfigureAwait(false);
        if (people.Refusal is not null)
        {
            return people.Refusal;
        }

        var warnings = await WarningsAsync(task, people.People.Select(p => p.EmploymentId).ToList(), cancellationToken).ConfigureAwait(false);
        var named = await NamesAsync(people.People.Select(p => p.EmploymentId), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { people = people.People.Select(p => new { p.EmploymentId, p.EmployeeNo, named.GetValueOrDefault(p.EmploymentId)?.Name, p.Via }), warnings });
    }

    public async Task<PeopleResult> AssignAsync(Guid id, TaskAssignment assignment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var stored = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (stored is null || !await CanReadAsync(stored, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var people = await ExpandAsync(stored, assignment, cancellationToken).ConfigureAwait(false);
        if (people.Refusal is not null)
        {
            return people.Refusal;
        }

        var warnings = await WarningsAsync(stored, people.People.Select(p => p.EmploymentId).ToList(), cancellationToken).ConfigureAwait(false);
        return await TransitionAsync(id, TaskActions.Assign, null, null, assignment.RowVersion, async (step, ct) =>
        {
            var task = step.Task;
            if (task.DueAt is null)
            {
                return PeopleResult.Fields(Error("dueAt", DueRequired)); // Draft → Assigned: at least one assignee, a due time and a reviewer (TFA-16)
            }

            if (task.ReviewerRule == "named" && task.ReviewerEmploymentId is null)
            {
                return PeopleResult.Fields(Error("reviewerEmploymentId", ReviewerRequired));
            }

            if (task.ReviewerEmploymentId is { } reviewer)
            {
                // The reviewer as a person: none of their employments works on the task, and none of their sign-ins made or assigned it (R-3892).
                var reviewers = await OwnEmployment.UsersAsync(db, [reviewer], ct).ConfigureAwait(false);
                var person = await db.Set<Employment>().AsNoTracking().Where(e => db.Set<Employment>().Any(r => r.Id == reviewer && r.PersonId == e.PersonId)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
                if (people.People.Any(p => person.Contains(p.EmploymentId)) || reviewers.Contains(actor.UserId) || reviewers.Contains(task.CreatedBy))
                {
                    return PeopleResult.Invalid(ReviewerIsAssignee); // BR-TFA-B, FR-XM-32: nobody reviews a task they assigned, made or work on
                }
            }

            task.AssignerUserId = actor.UserId;
            var instances = new List<WorkTask>();
            if (task.CompletionMode == "each" && people.People.Count > 1)
            {
                task.IsGroup = true;
                var checkpoints = await db.Set<TaskCheckpoint>().AsNoTracking().Where(c => c.TaskId == task.Id).OrderBy(c => c.SortOrder).ToListAsync(ct).ConfigureAwait(false);
                var n = 1;
                foreach (var person in people.People)
                {
                    var child = Instance(task, n++, step.Now);
                    db.Add(child);
                    instances.Add(child);
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    AddAssignee(child, person, step.Now);
                    foreach (var c in checkpoints)
                    {
                        db.Add(new TaskCheckpoint
                        {
                            Id = Guid.CreateVersion7(step.Now),
                            CompanyId = child.CompanyId,
                            TaskId = child.Id,
                            SortOrder = c.SortOrder,
                            Title = c.Title,
                            Required = c.Required,
                            EvidenceKinds = JsonDocument.Parse(c.EvidenceKinds.RootElement.GetRawText()),
                            CreatedAt = step.Now,
                            CreatedBy = actor.UserId,
                            UpdatedAt = step.Now,
                            UpdatedBy = actor.UserId,
                        });
                    }

                    TaskHistory.Add(db, child, "status", actor.UserId, step.CapturedAt, step.Now, step.Now, TaskStatuses.Draft, TaskStatuses.Assigned, details: new { action = TaskActions.Assign, group = task.Id });
                    TaskHistory.Raise(db, TaskNames.AssignedEvent, child, step.Now, actor.UserId, new Dictionary<string, object?> { ["employment_ids"] = new[] { person.EmploymentId }, ["group_id"] = task.Id });
                }

                await db.Set<TaskCheckpoint>().Where(c => c.TaskId == task.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false); // the group is worked only through its instances
            }
            else
            {
                foreach (var person in people.People)
                {
                    AddAssignee(task, person, step.Now);
                }

                TaskHistory.Raise(db, TaskNames.AssignedEvent, task, step.Now, actor.UserId,
                    new Dictionary<string, object?> { ["employment_ids"] = people.People.Select(p => p.EmploymentId).ToArray() });
            }

            step.Details["assignees"] = people.People.Count;
            step.Details["cross_entity"] = people.CrossEntity;
            step.Answer["warnings"] = warnings;
            step.Answer["instances"] = instances.Select(i => new { id = i.Id, taskNo = i.TaskNo }).ToList();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return null;
        }, cancellationToken, extraRoles: TaskActorRoles.Of(TaskActors.Assigner)).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ReassignAsync(Guid id, TaskReassignment reassignment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reassignment);
        if (string.IsNullOrWhiteSpace(reassignment.Reason) || reassignment.Reason.Length > TaskStateMachine.MaxText)
        {
            return PeopleResult.Fields(Error("reason", ReasonRequired));
        }

        if (reassignment.FromEmploymentId is not { } from || reassignment.ToEmploymentId is not { } to || from == to)
        {
            return PeopleResult.Fields(Error("toEmploymentId", AssigneeInvalid));
        }

        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var task = await LockAsync(id, cancellationToken).ConfigureAwait(false);
            if (task is null || !await CanReadAsync(task, cancellationToken).ConfigureAwait(false))
            {
                answer = PeopleResult.NotFound;
                return;
            }

            if (task.IsGroup || !Machine.Open.Contains(task.Status))
            {
                answer = PeopleResult.Conflict(task.IsGroup ? GroupTask : NotOpen);
                return;
            }

            if (reassignment.RowVersion is { } v && v != task.RowVersion)
            {
                answer = PeopleResult.Conflict(Stale);
                return;
            }

            var assignees = await ActiveAssigneesAsync(task.Id, cancellationToken).ConfigureAwait(false);
            var leaving = assignees.FirstOrDefault(a => a.EmploymentId == from);
            if (leaving is null)
            {
                answer = PeopleResult.Invalid(NotAssigned);
                return;
            }

            var roles = await RolesAsync(task, assignees, TaskPermissions.Assign, cancellationToken).ConfigureAwait(false);
            if (!roles.Has(TaskActors.Assigner) && !roles.Has(TaskActors.Manager))
            {
                answer = PeopleResult.Forbidden(TaskStateMachine.ActorNotAllowed);
                return;
            }

            var incoming = await ExpandAsync(task, new TaskAssignment([new TaskAssigneeWrite("employee", to)], null), cancellationToken).ConfigureAwait(false);
            if (incoming.Refusal is not null)
            {
                answer = incoming.Refusal;
                return;
            }

            if (assignees.Any(a => a.EmploymentId == to) || task.ReviewerEmploymentId == to)
            {
                answer = PeopleResult.Invalid(task.ReviewerEmploymentId == to ? ReviewerIsAssignee : AssigneeInvalid);
                return;
            }

            var now = clock.UtcNow;
            var person = incoming.People[0];
            var added = AddAssignee(task, person with { Via = "reassignment" }, now);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // the new row first: the old one names it
            leaving.Active = false;
            leaving.EndedAt = now;
            leaving.EndedReason = reassignment.Reason.Trim();
            leaving.ReplacedById = added.Id;
            EmploymentApplier.Bump(leaving, now, actor.UserId);
            task.ReassignFlaggedAt = null;
            EmploymentApplier.Bump(task, now, actor.UserId);
            TaskHistory.Add(db, task, "assignment", actor.UserId, now, now, now, reason: reassignment.Reason, details: new { from_employment_id = from, to_employment_id = to });
            TaskHistory.Raise(db, TaskNames.AssignedEvent, task, now, actor.UserId, new Dictionary<string, object?> { ["employment_ids"] = new[] { to }, ["reassigned_from"] = from });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(task, cancellationToken).ConfigureAwait(false));
        }).ConfigureAwait(false);
        return answer!;
    }

    // ================================================================== people

    private sealed record Person(Guid EmploymentId, string EmployeeNo, string Via, Guid? SourceId);

    private sealed record Expansion(PeopleResult? Refusal, IReadOnlyList<Person> People, bool CrossEntity);

    /// <summary>The people an assignment reaches today (frozen), each within the caller's scope of <c>hrm.tasks.assign</c>, with the cross-company rule (TFA-69).</summary>
    private async Task<Expansion> ExpandAsync(WorkTask task, TaskAssignment assignment, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(TaskPermissions.Assign, ct).ConfigureAwait(false))
        {
            return new(PeopleResult.Forbidden(), [], false);
        }

        var items = assignment.Assignees ?? [];
        if (items.Count == 0)
        {
            return new(PeopleResult.Fields(Error("assignees", AssigneesRequired)), [], false);
        }

        if (items.Any(i => i.Kind is null || !AssigneeKinds.Contains(i.Kind) || i.Id is null) || items.Count > 100)
        {
            return new(PeopleResult.Fields(Error("assignees", AssigneeInvalid)), [], false);
        }

        var today = await TodayAsync(task.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var people = new Dictionary<Guid, Person>();
        foreach (var item in items)
        {
            var id = item.Id!.Value;
            var current = db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.CompanyId == task.CompanyId && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today));
            var employments = item.Kind switch
            {
                "employee" => db.Set<Employment>().AsNoTracking().Where(e => e.Id == id),
                "team" => db.Set<Employment>().AsNoTracking().Where(e => current.Any(a => a.EmploymentId == e.Id && a.ManagerEmploymentId == id)),
                _ => db.Set<Employment>().AsNoTracking().Where(e => current.Any(a => a.EmploymentId == e.Id && a.OrgUnitId == id)),
            };
            var found = await employments.Where(e => e.CompanyId == task.CompanyId && CurrentEmployment.Contains(e.Status)).OrderBy(e => e.EmployeeNo)
                .Select(e => new { e.Id, e.EmployeeNo }).Take(MaxAssignees + 1).ToListAsync(ct).ConfigureAwait(false);
            if (found.Count == 0)
            {
                return new(PeopleResult.Fields(Error("assignees", AssigneeInvalid)), [], false);
            }

            foreach (var e in found)
            {
                people.TryAdd(e.Id, new Person(e.Id, e.EmployeeNo, item.Kind!, item.Kind == "employee" ? null : id));
            }
        }

        if (people.Count > MaxAssignees)
        {
            return new(PeopleResult.Invalid(TooManyAssignees), [], false);
        }

        var outside = 0;
        foreach (var p in people.Values)
        {
            if (!await scope.AllowsAsync(new TaskAssignee { CompanyId = task.CompanyId, EmploymentId = p.EmploymentId }, TaskScope.Assignees, "assign", Source, ct).ConfigureAwait(false))
            {
                outside++;
            }
        }

        if (outside > 0)
        {
            return new(PeopleResult.Forbidden(OutOfScope) with { Extensions = new Dictionary<string, object?> { ["outside"] = outside } }, [], false);
        }

        // R-1006, FR-XM-32, review S1.67a M4: a task of a field-duty type gives attendance mode D cover, so nobody assigns one to their own employment.
        if (await db.Set<TaskType>().AnyAsync(x => x.Id == task.TypeId && x.FieldDuty, ct).ConfigureAwait(false))
        {
            var ids = people.Keys.ToList();
            if (await OwnEmployment.AnyAsync(db, ids, actor.UserId, ct).ConfigureAwait(false))
            {
                return new(PeopleResult.Forbidden(FieldDutyOwnRefused), [], false);
            }
        }

        // TFA-69: a company the caller does not work for is another legal entity: the explicit permission and that company's consent are both needed.
        var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentEmployment.Contains(e.Status)).Select(e => e.CompanyId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var cross = mine.Count > 0 && !mine.Contains(task.CompanyId);
        if (cross && (!await permissions.HasPermissionAsync(TaskPermissions.AssignCrossEntity, ct).ConfigureAwait(false)
            || !await callerAccess.CoversCompanyAsync(TaskPermissions.AssignCrossEntity, task.CompanyId, ct).ConfigureAwait(false)
            || !await settings.BoolAsync(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmTfaCrossEntityAllowed, task.CompanyId, ct).ConfigureAwait(false)))
        {
            return new(PeopleResult.Forbidden(CrossEntityRefused), [], true);
        }

        return new(null, [.. people.Values], cross);
    }

    private TaskAssignee AddAssignee(WorkTask task, Person person, DateTimeOffset now)
    {
        var row = new TaskAssignee
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = task.CompanyId,
            TaskId = task.Id,
            EmploymentId = person.EmploymentId,
            AssignedVia = person.Via,
            SourceId = person.SourceId,
            Active = true,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
        };
        db.Add(row);
        return row;
    }

    private WorkTask Instance(WorkTask group, int n, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        CompanyId = group.CompanyId,
        TaskNo = group.TaskNo + "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture),
        TypeId = group.TypeId,
        TemplateId = group.TemplateId,
        Title = group.Title,
        Description = group.Description,
        Instructions = group.Instructions,
        Deliverables = group.Deliverables,
        Priority = group.Priority,
        StartDate = group.StartDate,
        DueAt = group.DueAt,
        ExpectedMinutes = group.ExpectedMinutes,
        OrgUnitId = group.OrgUnitId,
        LocationId = group.LocationId,
        ProjectRef = group.ProjectRef,
        ActivityCode = group.ActivityCode,
        AssignerUserId = actor.UserId,
        ReviewerRule = group.ReviewerRule,
        ReviewerEmploymentId = group.ReviewerEmploymentId,
        CompletionMode = group.CompletionMode,
        ParentTaskId = group.Id,
        LocationPolicy = JsonDocument.Parse(group.LocationPolicy.RootElement.GetRawText()),
        EvidenceRules = JsonDocument.Parse(group.EvidenceRules.RootElement.GetRawText()),
        CheckpointsOrdered = group.CheckpointsOrdered,
        AssignedSiteId = group.AssignedSiteId,
        AssignedPoint = group.AssignedPoint,
        AssignedRadiusM = group.AssignedRadiusM,
        DependsOn = JsonDocument.Parse(group.DependsOn.RootElement.GetRawText()),
        BlockStart = group.BlockStart,
        Custom = JsonDocument.Parse(group.Custom.RootElement.GetRawText()),
        Status = TaskStatuses.Assigned,
        CreatedAt = now,
        CreatedBy = group.CreatedBy,
        UpdatedAt = now,
        UpdatedBy = actor.UserId,
    };

    /// <summary>
    /// Advice for the person assigning (FR-HRM-TFA-10): approved leave and rest days or holidays between the start (or today) and the due day, at most 31 days, and
    /// open tasks at or above <c>hrm.tfa.workload_limit</c>, and a due time outside the shift of the due day. Never a refusal.
    /// </summary>
    private async Task<List<object>> WarningsAsync(WorkTask task, IReadOnlyList<Guid> employmentIds, CancellationToken ct)
    {
        var warnings = new List<object>();
        var today = await TodayAsync(task.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var first = task.StartDate is { } s && s > today ? s : today;
        var zone = await applier.ZoneAsync(task.CompanyId, ct).ConfigureAwait(false);
        var last = task.DueAt is { } due ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(due, zone).DateTime) : first;
        if (last < first)
        {
            last = first;
        }

        if (last.DayNumber - first.DayNumber >= MaxWarningDays)
        {
            last = first.AddDays(MaxWarningDays - 1);
        }

        var limit = await settings.IntAsync(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmTfaWorkloadLimit, task.CompanyId, 0, ct).ConfigureAwait(false);
        var open = Machine.Open.ToList();
        foreach (var employmentId in employmentIds.Take(200))
        {
            var leaveDays = (await leave.ForAsync(employmentId, first, last, ct).ConfigureAwait(false)).Select(d => d.Date).Distinct().Order().ToList();
            var restDays = new List<DateOnly>();
            for (var day = first; day <= last; day = day.AddDays(1))
            {
                if (await shifts.ReadAsync(employmentId, day, ct).ConfigureAwait(false) is { } shift
                    && (shift.DayType == Erp.Hrm.Contracts.Attendance.DayTypes.WeeklyOff || shift.DayType == Erp.Hrm.Contracts.Attendance.DayTypes.Holiday))
                {
                    restDays.Add(day);
                }
            }

            int? openTasks = null;
            if (limit > 0)
            {
                openTasks = await db.Set<TaskAssignee>().AsNoTracking()
                    .CountAsync(a => a.EmploymentId == employmentId && a.Active && db.Set<WorkTask>().Any(t => t.Id == a.TaskId && open.Contains(t.Status)), ct).ConfigureAwait(false);
            }

            if (leaveDays.Count > 0)
            {
                warnings.Add(new { employmentId, kind = "approved_leave", days = leaveDays });
            }

            if (restDays.Count > 0)
            {
                warnings.Add(new { employmentId, kind = "rest_day", days = restDays });
            }

            if (openTasks is { } count && count >= limit)
            {
                warnings.Add(new { employmentId, kind = "workload", openTasks = count, limit });
            }

            if (task.DueAt is { } dueAt && await OutsideShiftAsync(employmentId, TimeZoneInfo.ConvertTime(dueAt, zone).DateTime, ct).ConfigureAwait(false) is { } hours)
            {
                warnings.Add(new { employmentId, kind = "outside_shift", start = hours.Start, end = hours.End });
            }
        }

        return warnings;
    }

    /// <summary>
    /// The shift of the due day when the due time (company wall clock) falls outside it (FR-HRM-TFA-10, R-3290): a working day with shift times; a night shift that
    /// started the day before and still runs at the due time counts as inside. Null when nothing is to be said (no shift known, or a rest day, which has its own warning).
    /// </summary>
    private async Task<(TimeOnly Start, TimeOnly End)?> OutsideShiftAsync(Guid employmentId, DateTime due, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(due);
        var time = TimeOnly.FromDateTime(due);
        if (await shifts.ReadAsync(employmentId, day, ct).ConfigureAwait(false) is not { DayType: Erp.Hrm.Contracts.Attendance.DayTypes.Working, Start: { } start, End: { } end } shift)
        {
            return null;
        }

        if (time >= start && (shift.CrossesMidnight || time <= end))
        {
            return null;
        }

        return await shifts.ReadAsync(employmentId, day.AddDays(-1), ct).ConfigureAwait(false) is { CrossesMidnight: true, DayType: Erp.Hrm.Contracts.Attendance.DayTypes.Working, End: { } before } && time <= before
            ? null
            : (start, end);
    }
}
