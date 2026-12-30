using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// Reads (slice S1.67a; FR-HRM-TFA-22, -25, -33, -35, -45, -46, -49, -53, -67, R-992): the list of the tasks the caller may see, the caller's own, one task, its history and its
/// submissions. Overdue is worked out in the query and the answer, never stored. No answer carries a person's position: a task event shows its result and distance
/// only (the map and the evidence permission are part b and S1.64c).
/// </summary>
internal sealed partial class TaskService
{
    private const int MaxPage = 200;

    public async Task<PeopleResult> ListAsync(TaskQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(TaskPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var scoped = await scope.ApplyAsync(db.Set<TaskAssignee>().AsNoTracking().Where(a => a.Active), TaskScope.Assignees, "read", Source, cancellationToken).ConfigureAwait(false);
        var me = actor.UserId;
        var tasks = db.Set<WorkTask>().AsNoTracking().Where(t => !t.IsGroup
            && (scoped.Any(a => a.TaskId == t.Id) || t.CreatedBy == me || t.AssignerUserId == me));
        return await PageAsync(tasks, query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> MineAsync(TaskQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var tasks = db.Set<WorkTask>().AsNoTracking().Where(t => !t.IsGroup && t.Status != TaskStatuses.Draft
            && db.Set<TaskAssignee>().Any(a => a.TaskId == t.Id && a.Active && mine.Contains(a.EmploymentId)));
        return await PageAsync(tasks, query with { EmploymentId = null }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var task = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (task is null || !await CanReadAsync(task, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var body = await BodyAsync(task, cancellationToken).ConfigureAwait(false);
        await NameAsync(body, cancellationToken, "assignees", "formerAssignees").ConfigureAwait(false);
        var checkpoints = await db.Set<TaskCheckpoint>().AsNoTracking().Where(c => c.TaskId == task.Id).OrderBy(c => c.SortOrder)
            .Select(c => new { id = c.Id, c.SortOrder, c.Title, c.Required, evidenceKinds = c.EvidenceKinds, c.CompletedAt, c.CompletedBy, c.Note, rowVersion = c.RowVersion })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        body["checkpoints"] = JsonSerializer.SerializeToNode(checkpoints.Select(c => new
        {
            c.id, c.SortOrder, c.Title, c.Required, evidenceKinds = c.evidenceKinds.RootElement, c.CompletedAt, c.CompletedBy, c.Note, c.rowVersion,
        }), JsonSerializerOptions.Web);
        if (task.IsGroup)
        {
            var instances = await db.Set<WorkTask>().AsNoTracking().Where(c => c.ParentTaskId == task.Id).OrderBy(c => c.TaskNo)
                .Select(c => new { id = c.Id, taskNo = c.TaskNo, status = c.Status, dueAt = c.DueAt }).ToListAsync(cancellationToken).ConfigureAwait(false);
            body["instances"] = JsonSerializer.SerializeToNode(instances, JsonSerializerOptions.Web);
        }

        // TFA-35, -68 (part): the events that take the position, so the person knows before it happens.
        body["locationEvents"] = JsonSerializer.SerializeToNode(TaskLocationPolicy.Parse(task.LocationPolicy.RootElement).Policy.Events, JsonSerializerOptions.Web);
        return new PeopleResult(PeopleOutcome.Done, Body: body);
    }

    public async Task<PeopleResult> HistoryAsync(Guid id, CancellationToken cancellationToken)
    {
        var task = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (task is null || !await CanReadAsync(task, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var assignee = await db.Set<TaskAssignee>().AsNoTracking().AnyAsync(a => a.TaskId == task.Id && mine.Contains(a.EmploymentId), cancellationToken).ConfigureAwait(false);
        var rows = await db.Set<TaskActivity>().AsNoTracking().Where(a => a.TaskId == task.Id && (!assignee || a.Visibility == "all"))
            .OrderBy(a => a.CapturedAt).ThenBy(a => a.Id).Take(2000).ToListAsync(cancellationToken).ConfigureAwait(false);
        var metres = await MetresShownAsync(task, rows, cancellationToken).ConfigureAwait(false);
        var actors = await ActorsAsync(rows.Select(a => (Guid?)a.ActorUserId), task.CompanyId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            taskId = task.Id,
            items = rows.Select(a => new
            {
                id = a.Id,
                kind = a.Kind,
                actorUserId = a.ActorUserId,
                actor = Who(actors, a.ActorUserId),
                capturedAt = a.CapturedAt,
                receivedAt = a.ReceivedAt,
                fromStatus = a.FromStatus,
                toStatus = a.ToStatus,
                reason = a.Reason,
                comment = a.Comment,
                visibility = a.Visibility,
                workMinutes = a.WorkMinutes,
                details = metres(a) ? a.Details?.RootElement : WithoutMetres(a.Details),
                fromPhone = a.DeviceId is not null,
            }),
        });
    }

    private static Named? Who(Dictionary<Guid, Named> actors, Guid? user) => user is { } u ? actors.GetValueOrDefault(u) : null;

    private const string Metres = "distance_m";

    /// <summary>
    /// Whether the reader sees how many metres from the site an entry was made: their own entries, and those of people whose location evidence a role of theirs shows with the grid cell
    /// (R-973, R-1929, R-2284; review S1.84 M3). Everybody else keeps the verdict (<c>location</c>, <c>flagged</c>).
    /// </summary>
    private async Task<Func<TaskActivity, bool>> MetresShownAsync(WorkTask task, List<TaskActivity> rows, CancellationToken ct)
    {
        var measured = rows.Where(a => a.Details is { RootElement.ValueKind: System.Text.Json.JsonValueKind.Object } d && d.RootElement.TryGetProperty(Metres, out _)).ToList();
        if (measured.TrueForAll(a => a.ActorUserId == actor.UserId))
        {
            return _ => true;
        }

        var people = db.Set<TaskAssignee>().AsNoTracking().Where(a => a.TaskId == task.Id).Select(a => a.EmploymentId);
        var persons = await db.Set<Employment>().AsNoTracking().Where(e => people.Contains(e.Id) && e.UserRef != null).ToListAsync(ct).ConfigureAwait(false);
        var target = People<LocationEvidence>(v => v.CompanyId, v => v.EmploymentId, LocationEvidenceAccess.Fields.Resource);
        var plan = await fields.PlanAsync(LocationEvidenceAccess.Fields, target, "read", Source, ct).ConfigureAwait(false);
        var open = persons.Where(e => plan.OfCovered(new LocationEvidence { CompanyId = e.CompanyId, EmploymentId = e.Id }).Of("grid_cell") >= FieldAccessLevel.ReadOnly).Select(e => e.UserRef!.Value).ToHashSet();
        return a => a.ActorUserId == actor.UserId || (a.ActorUserId is { } by && open.Contains(by));
    }

    private static System.Text.Json.JsonElement? WithoutMetres(System.Text.Json.JsonDocument? details) =>
        details is not { RootElement: { ValueKind: System.Text.Json.JsonValueKind.Object } root } || !root.TryGetProperty(Metres, out _) ? details?.RootElement
            : System.Text.Json.JsonSerializer.SerializeToElement(root.EnumerateObject().Where(p => p.Name != Metres).ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal));

    public async Task<PeopleResult> SubmissionsAsync(Guid id, CancellationToken cancellationToken)
    {
        var task = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (task is null || !await CanReadAsync(task, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await MaySeeEvidenceAsync(task, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await db.Set<TaskSubmission>().AsNoTracking().Where(s => s.TaskId == task.Id).OrderBy(s => s.RevisionNo).ToListAsync(cancellationToken).ConfigureAwait(false);
        var fileInfo = (await files.CurrentDetailsAsync(TaskNames.OwnerType, task.Id, null, cancellationToken).ConfigureAwait(false)).ToDictionary(f => f.Id);
        var people = await NamesAsync(rows.Select(s => s.EmploymentId), cancellationToken).ConfigureAwait(false);
        var deciders = await ActorsAsync(rows.Select(s => s.DecidedBy), task.CompanyId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            taskId = task.Id,
            items = rows.Select(s => new
            {
                id = s.Id,
                revisionNo = s.RevisionNo,
                status = s.Status,
                submittedAt = s.SubmittedAt,
                submittedBy = s.SubmittedBy,
                employmentId = s.EmploymentId,
                submitter = people.GetValueOrDefault(s.EmploymentId),
                decider = Who(deciders, s.DecidedBy),
                summary = s.Summary,
                workMinutes = s.WorkMinutes,
                answers = s.Answers?.RootElement,
                files = (s.FileIds.Deserialize<List<Guid>>() ?? []).Select(f => fileInfo.TryGetValue(f, out var info)
                    ? new { id = f, fileName = (string?)info.FileName, kind = info.DocumentType, contentType = (string?)info.ContentType, scan = (string?)info.Status }
                    : new { id = f, fileName = (string?)null, kind = (string?)null, contentType = (string?)null, scan = (string?)"removed" }),
                recipientName = s.RecipientName,
                signatureFileId = s.SignatureFileId,
                signedAt = s.SignedAt,
                decidedAt = s.DecidedAt,
                decidedBy = s.DecidedBy,
                decisionComment = s.DecisionComment,
            }),
        });
    }

    /// <summary>
    /// Evidence (files, signatures, answers; FR-HRM-TFA-46, -62) is seen by the task's active assignees (review S1.67a M2), the person who has its review to decide, its named reviewer, and holders of
    /// <c>hrm.tasks.view_evidence</c> whose scope covers an assignee. Each download is the kernel's access-logged file route (sensitive files).
    /// </summary>
    internal async Task<bool> MaySeeEvidenceAsync(WorkTask task, CancellationToken ct)
    {
        var mine = await MyEmploymentsAsync(ct).ConfigureAwait(false);
        if (await db.Set<TaskAssignee>().AsNoTracking().AnyAsync(a => a.TaskId == task.Id && a.Active && mine.Contains(a.EmploymentId), ct).ConfigureAwait(false)
            || (task.ReviewerEmploymentId is { } r && mine.Contains(r)) || await IsReviewingAsync(task, ct).ConfigureAwait(false))
        {
            return true;
        }

        if (!await permissions.HasPermissionAsync(TaskPermissions.ViewEvidence, ct).ConfigureAwait(false))
        {
            return false;
        }

        var people = db.Set<TaskAssignee>().AsNoTracking().Where(a => a.TaskId == task.Id && a.Active);
        return await (await scope.ApplyAsync(people, TaskScope.Assignees, "view_evidence", Source, ct).ConfigureAwait(false)).AnyAsync(ct).ConfigureAwait(false);
    }

    private async Task<PeopleResult> PageAsync(IQueryable<WorkTask> tasks, TaskQuery query, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var open = Machine.Open.ToList();
        var listCompany = query.CompanyId ?? (await MyCompanyAsync(ct).ConfigureAwait(false));
        var zone = listCompany is { } lc ? await applier.ZoneAsync(lc, ct).ConfigureAwait(false) : TimeZoneInfo.Utc;
        if (query.CompanyId is { } company)
        {
            tasks = tasks.Where(t => t.CompanyId == company);
        }

        if (query.Status is { } status)
        {
            tasks = tasks.Where(t => t.Status == status);
        }

        if (query.Overdue == true)
        {
            tasks = tasks.Where(t => t.DueAt != null && t.DueAt < now && open.Contains(t.Status)); // TFA-22: worked out, never stored
        }

        if (query.EmploymentId is { } employment)
        {
            tasks = tasks.Where(t => db.Set<TaskAssignee>().Any(a => a.TaskId == t.Id && a.Active && a.EmploymentId == employment));
        }

        if (query.TypeCode is { } typeCode)
        {
            tasks = tasks.Where(t => db.Set<TaskType>().Any(x => x.Id == t.TypeId && x.Code == typeCode));
        }

        if (query.Priority is { Length: > 0 } priority)
        {
            tasks = tasks.Where(t => t.Priority == priority);
        }

        if (query.DueFrom is not null || query.DueTo is not null)
        {
            // Company dates (FR-HRM-TFA-25): a day is the span of the company's calendar day, both ends included.
            if (query.DueFrom is { } dueFrom)
            {
                var start = StartOf(dueFrom, zone);
                tasks = tasks.Where(t => t.DueAt != null && t.DueAt >= start);
            }

            if (query.DueTo is { } dueTo)
            {
                var end = StartOf(dueTo.AddDays(1), zone);
                tasks = tasks.Where(t => t.DueAt != null && t.DueAt < end);
            }
        }

        if (query.LocationId is { } locationId)
        {
            tasks = tasks.Where(t => t.LocationId == locationId);
        }

        if (query.OrgUnitId is { } unitId)
        {
            tasks = tasks.Where(t => t.OrgUnitId == unitId);
        }

        if (query.AssignerUserId is { } assignerId)
        {
            tasks = tasks.Where(t => t.AssignerUserId == assignerId);
        }

        if (query.Search is { Length: > 0 } search)
        {
            var pattern = global::Erp.BuildingBlocks.Infrastructure.Persistence.ListSearch.Pattern(search.Trim());
            tasks = tasks.Where(t => EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(t.Title), pattern) || EF.Functions.ILike(t.TaskNo, pattern)
                || db.Set<TaskAssignee>().Any(a => a.TaskId == t.Id && a.Active && db.Set<Employment>().Any(e => e.Id == a.EmploymentId && EF.Functions.ILike(e.EmployeeNo, pattern)))); // title, number or an assignee's employee number (TFA-67)
        }

        var limit = Math.Clamp(query.Limit ?? 50, 1, MaxPage);
        var offset = Math.Max(0, query.Offset ?? 0);
        var total = await tasks.CountAsync(ct).ConfigureAwait(false);
        var page = await tasks.OrderBy(t => t.DueAt == null).ThenBy(t => t.DueAt).ThenBy(t => t.TaskNo).Skip(offset).Take(limit).ToListAsync(ct).ConfigureAwait(false);
        var ids = page.Select(t => t.Id).ToList();
        var people = await db.Set<TaskAssignee>().AsNoTracking().Where(a => ids.Contains(a.TaskId) && a.Active)
            .Join(db.Set<Employment>().AsNoTracking(), a => a.EmploymentId, e => e.Id, (a, e) => new { a.TaskId, a.EmploymentId, e.EmployeeNo })
            .ToListAsync(ct).ConfigureAwait(false);
        var named = await NamesAsync(people.Select(p => p.EmploymentId), ct).ConfigureAwait(false);
        var types = await db.Set<TaskType>().AsNoTracking().Where(x => page.Select(t => t.TypeId).Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Code, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            total,
            limit,
            offset,
            items = page.Select(t => new
            {
                id = t.Id,
                taskNo = t.TaskNo,
                companyId = t.CompanyId,
                typeCode = types.GetValueOrDefault(t.TypeId),
                title = t.Title,
                priority = t.Priority,
                status = t.Status,
                overdue = Machine.IsOverdue(t.Status, t.DueAt, now),
                startDate = t.StartDate,
                dueAt = t.DueAt,
                dueDate = t.DueAt == null ? (DateOnly?)null : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t.DueAt.Value, zone).DateTime),
                parentTaskId = t.ParentTaskId,
                blockedReason = t.BlockedReason,
                reassignFlagged = t.ReassignFlaggedAt is not null,
                assignees = people.Where(p => p.TaskId == t.Id).Select(p => new { p.EmploymentId, p.EmployeeNo, named.GetValueOrDefault(p.EmploymentId)?.Name }),
                rowVersion = t.RowVersion,
            }),
        });
    }

    /// <summary>One task as answered: its header, overdue worked out now, its active assignees, the assigned location (a site, or the workplace point and radius).</summary>
    private async Task<JsonObject> BodyAsync(WorkTask t, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var people = await db.Set<TaskAssignee>().AsNoTracking().Where(a => a.TaskId == t.Id)
            .Join(db.Set<Employment>().AsNoTracking(), a => a.EmploymentId, e => e.Id, (a, e) => new { a.EmploymentId, e.EmployeeNo, a.AssignedVia, a.Active, a.EndedAt })
            .ToListAsync(ct).ConfigureAwait(false);
        var type = await db.Set<TaskType>().AsNoTracking().Where(x => x.Id == t.TypeId).Select(x => new { x.Code, x.VersionNo, x.NameI18n }).FirstAsync(ct).ConfigureAwait(false);
        object? place = null;
        if (t.AssignedSiteId is { } site)
        {
            place = new { siteId = site };
        }
        else if (t.AssignedPoint is { } sealedPoint)
        {
            var point = TaskPlaceCodec.Open(sealedPoint, await keys.GetAsync(ct).ConfigureAwait(false), TaskNames.AssignedPointPurpose);
            place = new { latitude = point.Latitude, longitude = point.Longitude, radiusM = t.AssignedRadiusM };
        }

        var body = JsonSerializer.SerializeToNode(new
        {
            id = t.Id,
            taskNo = t.TaskNo,
            companyId = t.CompanyId,
            type = new { code = type.Code, versionNo = type.VersionNo, name = type.NameI18n.RootElement },
            templateId = t.TemplateId,
            title = t.Title,
            description = t.Description,
            instructions = t.Instructions,
            deliverables = t.Deliverables,
            priority = t.Priority,
            status = t.Status,
            closureReason = t.ClosureReason,
            overdue = Machine.IsOverdue(t.Status, t.DueAt, now),
            startDate = t.StartDate,
            dueAt = t.DueAt,
            expectedMinutes = t.ExpectedMinutes,
            orgUnitId = t.OrgUnitId,
            locationId = t.LocationId,
            projectRef = t.ProjectRef,
            assignerUserId = t.AssignerUserId,
            createdBy = t.CreatedBy,
            reviewerRule = t.ReviewerRule,
            reviewerEmploymentId = t.ReviewerEmploymentId,
            completionMode = t.CompletionMode,
            isGroup = t.IsGroup,
            parentTaskId = t.ParentTaskId,
            locationPolicy = t.LocationPolicy.RootElement,
            evidenceRules = t.EvidenceRules.RootElement,
            checkpointsOrdered = t.CheckpointsOrdered,
            assignedLocation = place,
            dependsOn = t.DependsOn.RootElement,
            blockStart = t.BlockStart,
            reworkCount = t.ReworkCount,
            reviewInstanceId = t.WorkflowInstanceId,
            acknowledgedAt = t.AcknowledgedAt,
            startedAt = t.StartedAt,
            submittedAt = t.SubmittedAt,
            completedAt = t.CompletedAt,
            closedAt = t.ClosedAt,
            blockedReason = t.BlockedReason,
            reassignFlaggedAt = t.ReassignFlaggedAt,
            activityCode = t.ActivityCode,
            orgUnit = await PlaceNameAsync(Erp.Kernel.Contracts.Org.OrgRecordKind.OrgUnit, t.OrgUnitId, ct).ConfigureAwait(false),
            location = await PlaceNameAsync(Erp.Kernel.Contracts.Org.OrgRecordKind.Location, t.LocationId, ct).ConfigureAwait(false),
            activity = await ActivityAsync(t.ActivityCode, ct).ConfigureAwait(false),
            dependencies = await DependenciesAsync(t, ct).ConfigureAwait(false),
            custom = t.Custom.RootElement,
            assignees = people.Where(p => p.Active).Select(p => new { p.EmploymentId, p.EmployeeNo, via = p.AssignedVia }),
            formerAssignees = people.Where(p => !p.Active).Select(p => new { p.EmploymentId, p.EmployeeNo, p.EndedAt }),
            rowVersion = t.RowVersion,
        }, JsonSerializerOptions.Web)!.AsObject();
        return body;
    }

    /// <summary>The code and name of the department or work location of a task, or null (FR-HRM-TFA-03: the page shows where the work is).</summary>
    private async Task<object?> PlaceNameAsync(Erp.Kernel.Contracts.Org.OrgRecordKind kind, Guid? id, CancellationToken ct)
    {
        if (id is not { } one)
        {
            return null;
        }

        var found = await org.FindAsync(kind, [one], ct).ConfigureAwait(false);
        return found.Count == 0 ? null : new { code = found[0].Code, name = found[0].Name };
    }

    private async Task<object?> ActivityAsync(string? code, CancellationToken ct)
    {
        if (code is null)
        {
            return null;
        }

        var item = (await optionLists.ItemsAsync(TaskNames.ActivityList, false, ct).ConfigureAwait(false)).FirstOrDefault(i => i.Code == code);
        return item is null ? null : new { code, name = new { en = item.Label.En, ur = item.Label.Ur } };
    }

    /// <summary>The tasks this one waits for (FR-HRM-TFA-06): number and status; the title only of a task the reader may open (R-3291).</summary>
    private async Task<List<object>> DependenciesAsync(WorkTask t, CancellationToken ct)
    {
        var ids = JsonSerializer.Deserialize<List<Guid>>(t.DependsOn.RootElement.GetRawText()) ?? [];
        var rows = await db.Set<WorkTask>().AsNoTracking().Where(x => ids.Contains(x.Id) && x.CompanyId == t.CompanyId).OrderBy(x => x.TaskNo).ToListAsync(ct).ConfigureAwait(false);
        var answer = new List<object>();
        foreach (var x in rows)
        {
            var readable = await CanReadAsync(x, ct).ConfigureAwait(false);
            answer.Add(new { id = x.Id, taskNo = x.TaskNo, status = x.Status, title = readable ? x.Title : null, readable });
        }

        return answer;
    }

    /// <summary>The company of the caller's current employment (the zone company dates are read in when no company is named).</summary>
    private async Task<Guid?> MyCompanyAsync(CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentEmployment.Contains(e.Status)).OrderBy(e => e.Id).Select(e => (Guid?)e.CompanyId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <summary>The first instant of a company calendar day.</summary>
    private static DateTimeOffset StartOf(DateOnly day, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }
}
