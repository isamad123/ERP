using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Attendance.Location;
using Erp.Hrm.Infrastructure.Tasks.Reports;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// The part-b reads of field tasks (slice S1.67b items 12, 13 and 16; FR-HRM-TFA-25, -33, -45, -47, -49, -52, -54, -57, -68; R-1052 to R-1054): what the employee's supervisors see,
/// one person's activity, the task map and "refresh assignees". Every answer applies the permission and the data scope of its own action (a person outside the scope gets "not found"),
/// and none names a position except the single-point map, which needs <c>hrm.tasks.view_location</c>, is limited to the scope, and is written to the access log.
/// </summary>
internal sealed partial class TaskService : ITaskInsight
{
    public const string ExecutiveMapOff = "errors.hrm.task.map_executive_off";
    public const string DetailNeedsPermission = "errors.hrm.task.map_detail_needs_permission";
    public const string RefreshNothing = "errors.hrm.task.refresh_nothing_to_add";
    public const string RefreshNoGroups = "errors.hrm.task.refresh_no_groups";
    private const int MapPointLimit = 500;
    private const int MapCellLimit = 2000;
    private const int ActivityLimit = 500;

    /// <summary>The one field of a task point field rules decide: the exact position, class restricted in the data design (S1.81c, R-1929), asked on <c>hrm.tasks</c>.</summary>
    internal static readonly FieldCatalog PointFields = new("hrm.tasks", [new FieldInfo("position", "Position", "restricted")]);

    private static ScopeTarget<T> People<T>(Expression<Func<T, Guid?>> company, Expression<Func<T, Guid?>> employment, string resource = "hrm.tasks")
        where T : class =>
        new(resource, new Dictionary<ScopeDimension, Expression<Func<T, Guid?>>> { [ScopeDimension.Company] = company, [ScopeDimension.Employment] = employment },
            new Dictionary<string, Expression<Func<T, string?>>>());

    // ------------------------------------------------------------------ what my supervisor can see (TFA-68)

    public async Task<PeopleResult> VisibilityAsync(Guid taskId, CancellationToken cancellationToken)
    {
        var task = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken).ConfigureAwait(false);
        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var own = task is null ? null : await db.Set<TaskAssignee>().AsNoTracking().FirstOrDefaultAsync(a => a.TaskId == task.Id && a.Active && mine.Contains(a.EmploymentId), cancellationToken).ConfigureAwait(false);
        if (task is null || own is null)
        {
            return PeopleResult.NotFound; // only an assignee asks "who sees my task"; anyone else is not told it exists (R-992)
        }

        var today = await TodayAsync(task.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var managerId = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == own.EmploymentId && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today))
            .Select(a => a.ManagerEmploymentId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var named = await NamesAsync(new[] { managerId, task.ReviewerEmploymentId }.OfType<Guid>(), cancellationToken).ConfigureAwait(false);
        Named? On(Guid? id) => id is { } one ? named.GetValueOrDefault(one) : null;

        var items = TaskVisibilityRules.Items.Select(item => new
        {
            code = item.Code,
            labelKey = item.LabelKey,
            gate = item.Gate,
            parties = item.Parties.Select(p => p switch
            {
                TaskVisibilityRules.Assigner => (object?)new { kind = p, userId = task.AssignerUserId },
                TaskVisibilityRules.Reviewer => new { kind = p, person = On(task.ReviewerEmploymentId), rule = task.ReviewerRule },
                TaskVisibilityRules.LineManager => new { kind = p, person = On(managerId) },
                _ => new { kind = p, person = (object?)null, permission = item.Gate },
            }).ToList(),
        }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            taskId = task.Id,
            items,
            locationEvents = TaskLocationPolicy.Parse(task.LocationPolicy.RootElement).Policy.Events,
            reviewerNotesHidden = true, // a note marked for reviewers is never shown to the assignee (R-992)
            never = TaskVisibilityRules.NeverShown,
        });
    }

    // ------------------------------------------------------------------ one person's activity (TFA-49, -57)

    public async Task<PeopleResult> ActivityAsync(Guid? employmentIdOrOwn, DateOnly? firstDay, DateOnly? lastDay, int? limit, int? offset, CancellationToken cancellationToken)
    {
        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var employmentId = employmentIdOrOwn ?? mine.OrderBy(i => i).Cast<Guid?>().FirstOrDefault();
        var employment = employmentId is { } wanted ? await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == wanted, cancellationToken).ConfigureAwait(false) : null;
        if (employment is null)
        {
            return PeopleResult.NotFound;
        }

        employmentId = employment.Id;
        if (!mine.Contains(employment.Id))
        {
            if (!await permissions.HasPermissionAsync(TaskPermissions.AnalyticsIndividual, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            if (!await scope.AllowsAsync(new TaskAssignee { CompanyId = employment.CompanyId, EmploymentId = employment.Id }, TaskScope.Assignees,
                    TaskScope.ActionOf(TaskPermissions.AnalyticsIndividual), Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }
        }

        var today = await TodayAsync(employment.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var last = lastDay ?? today;
        var first = firstDay ?? last.AddDays(-90);
        if (first > last || last.DayNumber - first.DayNumber > 366)
        {
            return PeopleResult.Fields(Error("from", "errors.data.invalid_request"));
        }

        var zone = await applier.ZoneAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var start = StartOf(first, zone);
        var end = StartOf(last.AddDays(1), zone);
        var page = Math.Clamp(limit ?? 100, 1, ActivityLimit);
        var skip = Math.Max(0, offset ?? 0);
        var activity = db.Database.SqlQueryRaw<ActivityRow>("select * from hrm.rpt_tfa_activity").AsNoTracking()
            .Where(r => r.EmploymentId == employment.Id && r.CapturedAt >= start && r.CapturedAt < end);
        var total = await activity.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await activity.OrderByDescending(r => r.CapturedAt).ThenBy(r => r.TaskNo).Skip(skip).Take(page).ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var open = Machine.Open.ToList();
        var tasks = await db.Database.SqlQueryRaw<TaskRow>("select * from hrm.rpt_tfa_tasks").AsNoTracking()
            .Where(r => r.EmploymentId == employment.Id && (open.Contains(r.Status) || (r.CreatedAt >= start && r.CreatedAt < end)))
            .OrderBy(r => r.DueAt == null).ThenBy(r => r.DueAt).ThenBy(r => r.TaskNo).Take(ActivityLimit).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            employeeNo = employment.EmployeeNo,
            from = first,
            to = last,
            total,
            tasks = tasks.Select(t => new { t.TaskId, t.TaskNo, t.TypeCode, t.Status, t.Priority, t.DueAt, overdue = Machine.IsOverdue(t.Status, t.DueAt, now), t.ReworkCount }),
            items = rows.Select(r => new { r.TaskId, r.TaskNo, r.Kind, r.FromStatus, r.ToStatus, r.CapturedAt, r.WorkMinutes }),
        });
    }

    // ------------------------------------------------------------------ the map (TFA-47, -52, -54)

    public async Task<PeopleResult> MapAsync(TaskMapQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var wantsDetail = query.Detail == true;
        var ordinary = await permissions.HasPermissionAsync(TaskPermissions.Map, cancellationToken).ConfigureAwait(false);
        var executive = (!ordinary || query.Senior) && await permissions.HasPermissionAsync(TaskPermissions.MapExecutive, cancellationToken).ConfigureAwait(false);
        if (!executive && (!ordinary || query.Senior))
        {
            return PeopleResult.Forbidden();
        }

        if (executive)
        {
            return await SeniorMapAsync(query, cancellationToken).ConfigureAwait(false);
        }

        var action = TaskScope.ActionOf(TaskPermissions.Map);
        if (wantsDetail)
        {
            return await MapPointsAsync(query, cancellationToken).ConfigureAwait(false);
        }

        var all = db.Database.SqlQueryRaw<EventRow>("select * from hrm.rpt_tfa_events").AsNoTracking();
        var scoped = await scope.ApplyAsync(all, People<EventRow>(r => r.CompanyId, r => r.EmploymentId), action, Source, cancellationToken).ConfigureAwait(false);
        var q = MapFilter(scoped, query);
        var byResult = await q.GroupBy(r => r.Result).Select(g => new { result = g.Key, count = g.Count() }).OrderBy(g => g.result).ToListAsync(cancellationToken).ConfigureAwait(false);
        var byPlace = await q.GroupBy(r => new { r.TaskLocationId, r.Result }).Select(g => new { locationId = g.Key.TaskLocationId, result = g.Key.Result, count = g.Count() })
            .OrderBy(g => g.locationId).ThenBy(g => g.result).Take(MapCellLimit).ToListAsync(cancellationToken).ConfigureAwait(false);
        var byCell = await q.Where(r => r.GridCell != null).GroupBy(r => new { r.GridCell, r.Result }).Select(g => new { cell = g.Key.GridCell, result = g.Key.Result, count = g.Count() })
            .OrderBy(g => g.cell).ThenBy(g => g.result).Take(MapCellLimit).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { mode = "aggregated", executive = false, total = byResult.Sum(r => r.count), byResult, byPlace, byCell });
    }

    /// <summary>
    /// The map for senior management (TFA-54, MD-17; G35, R-3949): counts of task events for each named place of the companies that switched it on, and of no other company. A place whose events come from fewer
    /// people than the company's smallest group shows no count, and the totals are those of the places shown. No filter but the company, the days and the place, so no two answers can be set against each other.
    /// </summary>
    private async Task<PeopleResult> SeniorMapAsync(TaskMapQuery query, CancellationToken ct)
    {
        var companies = query.CompanyId is { } one ? [one] : await db.Set<Employment>().AsNoTracking().Select(e => e.CompanyId).Distinct().OrderBy(c => c).ToListAsync(ct).ConfigureAwait(false);
        var on = new List<Guid>();
        foreach (var company in companies)
        {
            if (await settings.BoolAsync(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmTfaExecutiveMapEnabled, company, ct).ConfigureAwait(false))
            {
                on.Add(company);
            }
        }

        if (on.Count == 0)
        {
            return PeopleResult.Forbidden(ExecutiveMapOff);
        }

        if (query.Detail == true || query.OrgUnitId is not null || !string.IsNullOrEmpty(query.Result) || !string.IsNullOrEmpty(query.EventKind))
        {
            return PeopleResult.Forbidden(DetailNeedsPermission);
        }

        var all = db.Database.SqlQueryRaw<EventRow>("select * from hrm.rpt_tfa_events").AsNoTracking();
        var scoped = await scope.ApplyAsync(all, People<EventRow>(r => r.CompanyId, r => r.EmploymentId), TaskScope.ActionOf(TaskPermissions.MapExecutive), Source, ct).ConfigureAwait(false);
        var q = MapFilter(scoped, query).Where(r => on.Contains(r.CompanyId) && r.TaskLocationId != null);
        var people = await q.GroupBy(r => new { r.CompanyId, Place = r.TaskLocationId!.Value }).Select(g => new { g.Key.CompanyId, g.Key.Place, People = g.Select(r => r.EmploymentId).Distinct().Count() })
            .ToListAsync(ct).ConfigureAwait(false);
        var results = await q.GroupBy(r => new { r.CompanyId, Place = r.TaskLocationId!.Value, r.Result }).Select(g => new { g.Key.CompanyId, g.Key.Place, g.Key.Result, N = g.Count() }).ToListAsync(ct).ConfigureAwait(false);
        var shown = new HashSet<(Guid Company, Guid Place)>();
        foreach (var company in people.GroupBy(p => p.CompanyId))
        {
            var floor = ExecutiveRules.Floor(await settings.IntAsync(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmExecMinGroupSize, company.Key, 0, ct).ConfigureAwait(false));
            shown.UnionWith(company.Where(p => p.People >= floor).Select(p => (company.Key, p.Place))); // no total is given that holds a hidden place, so none has to be hidden with it
        }

        var names = (await org.FindAsync(Erp.Kernel.Contracts.Org.OrgRecordKind.Location, [.. people.Select(p => p.Place).Distinct()], ct).ConfigureAwait(false)).ToDictionary(r => r.Id);
        shown.RemoveWhere(s => !names.ContainsKey(s.Place)); // a place that is no longer there has no name to show
        var rows = results.Where(r => shown.Contains((r.CompanyId, r.Place))).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            mode = "aggregated",
            executive = true,
            total = rows.Sum(r => r.N),
            byResult = rows.GroupBy(r => r.Result).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new { result = g.Key, count = g.Sum(r => r.N) }),
            byPlace = rows.OrderBy(r => names[r.Place].Code, StringComparer.Ordinal).ThenBy(r => r.Result, StringComparer.Ordinal).Select(r => new { locationId = (Guid?)r.Place, name = names[r.Place].Name, result = r.Result, count = r.N }),
            byCell = Array.Empty<object>(),
            hiddenPlaces = people.Any(p => !shown.Contains((p.CompanyId, p.Place))),
        });
    }

    private static IQueryable<EventRow> MapFilter(IQueryable<EventRow> q, TaskMapQuery query)
    {
        if (query.CompanyId is { } company)
        {
            q = q.Where(r => r.CompanyId == company);
        }

        if (query.LocationId is { } location)
        {
            q = q.Where(r => r.TaskLocationId == location);
        }

        if (query.OrgUnitId is { } unit)
        {
            q = q.Where(r => r.TaskOrgUnitId == unit);
        }

        if (query.From is { } from)
        {
            q = q.Where(r => r.EventDate >= from);
        }

        if (query.To is { } to)
        {
            q = q.Where(r => r.EventDate <= to);
        }

        if (query.Result is { Length: > 0 } result)
        {
            q = q.Where(r => r.Result == result);
        }

        if (query.EventKind is { Length: > 0 } kind)
        {
            q = q.Where(r => r.TaskEventKind == kind);
        }

        return q;
    }

    /// <summary>Single event points (TFA-47, -52): needs <c>hrm.tasks.view_location</c> over the person's scope; the person is not named, the points are not listed anywhere else, and the view is logged.</summary>
    private async Task<PeopleResult> MapPointsAsync(TaskMapQuery query, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(TaskPermissions.ViewLocation, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(DetailNeedsPermission);
        }

        var evidence = db.Set<LocationEvidence>().AsNoTracking().Where(v => v.SubjectKind == "task_event" && v.Position != null);
        var people = People<LocationEvidence>(v => v.CompanyId, v => v.EmploymentId);
        var action = TaskScope.ActionOf(TaskPermissions.ViewLocation);
        evidence = (await scope.ApplyAsync(evidence, people, action, Source, ct).ConfigureAwait(false))
            .Where((await fields.PlanAsync(PointFields, people, action, Source, ct).ConfigureAwait(false)).RowsWhere("position", FieldAccessLevel.ReadOnly)); // a role that hides restricted fields shows no point
        if (query.CompanyId is { } company)
        {
            evidence = evidence.Where(v => v.CompanyId == company);
        }

        if (query.LocationId is { } location)
        {
            evidence = evidence.Where(v => db.Set<WorkTask>().Any(t => t.Id == v.TaskId && t.LocationId == location));
        }

        if (query.OrgUnitId is { } unit)
        {
            evidence = evidence.Where(v => db.Set<WorkTask>().Any(t => t.Id == v.TaskId && t.OrgUnitId == unit));
        }

        if (query.From is { } from)
        {
            evidence = evidence.Where(v => v.EventDate >= from);
        }

        if (query.To is { } to)
        {
            evidence = evidence.Where(v => v.EventDate <= to);
        }

        if (query.Result is { Length: > 0 } result)
        {
            evidence = evidence.Where(v => v.Result == result);
        }

        if (query.EventKind is { Length: > 0 } kind)
        {
            evidence = evidence.Where(v => v.TaskEventKind == kind);
        }

        var rows = await evidence.OrderByDescending(v => v.CapturedAt).ThenBy(v => v.Id).Take(Math.Clamp(query.Limit ?? 200, 1, MapPointLimit)).ToListAsync(ct).ConfigureAwait(false);
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        var points = rows.Select(v =>
        {
            var p = LocationEvidenceCodec.Open(v.Position!, enc);
            return new { v.TaskId, kind = v.TaskEventKind, v.EventDate, v.CapturedAt, v.Result, v.DistanceM, v.SiteId, v.AccuracyM, latitude = p.Latitude, longitude = p.Longitude };
        }).ToList();
        if (points.Count > 0)
        {
            // X1 (R-3332): with what the view covered, as every look at other people's positions.
            var days = points.Select(p => p.EventDate).ToList();
            await accessLog.RecordAsync("hrm.location_evidence", null, ["position"], "view", points.Count, null,
                TaskViewScope(query, days.Min(), days.Max()), ct).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { mode = "points", total = points.Count, points });
    }

    private static string TaskViewScope(TaskMapQuery query, DateOnly first, DateOnly last) =>
        string.Create(CultureInfo.InvariantCulture, $"from={query.From ?? first:yyyy-MM-dd};to={query.To ?? last:yyyy-MM-dd}{(query.OrgUnitId is { } u ? $";unit={u:D}" : string.Empty)};precision=exact;view=task_map");

    // ------------------------------------------------------------------ my own points of one task (S1.70b item 10; MOB-92, ATT-79 pattern)

    public async Task<PeopleResult> MyLocationsAsync(Guid taskId, CancellationToken cancellationToken)
    {
        var task = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken).ConfigureAwait(false);
        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var assignee = task is not null && await db.Set<TaskAssignee>().AsNoTracking().AnyAsync(a => a.TaskId == task.Id && a.Active && mine.Contains(a.EmploymentId), cancellationToken).ConfigureAwait(false);
        if (task is null || !assignee)
        {
            return PeopleResult.NotFound; // only the person working on the task asks for their own points; nobody else is told it exists (R-992)
        }

        var rows = await db.Set<LocationEvidence>().AsNoTracking()
            .Where(v => v.SubjectKind == "task_event" && v.TaskId == task.Id && mine.Contains(v.EmploymentId))
            .OrderBy(v => v.CapturedAt).ThenBy(v => v.Id).Take(MapPointLimit).ToListAsync(cancellationToken).ConfigureAwait(false);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var shown = 0;
        var items = rows.Select(v =>
        {
            object? position = null;
            if (v.Position is { } sealedPosition)
            {
                var p = LocationEvidenceCodec.Open(sealedPosition, enc);
                position = new { latitude = p.Latitude, longitude = p.Longitude, accuracyM = v.AccuracyM };
                shown++;
            }

            return new
            {
                eventId = v.EventId,
                eventKind = v.TaskEventKind,
                capturedAt = v.CapturedAt,
                receivedAt = v.ReceivedAt,
                syncedLater = v.NetworkStatus == "offline", // OFF-08: shown as sent later
                locationStatus = v.LocationStatus,
                result = v.Result,
                distanceM = v.DistanceM,
                position,
            };
        }).ToList();
        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.location_evidence", null, ["position"], "view", shown, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { taskId = task.Id, items });
    }

    // ------------------------------------------------------------------ refresh assignees (finding 8)

    public async Task<PeopleResult> RefreshAssigneesAsync(Guid taskId, TaskRefresh refresh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refresh);
        if (!await permissions.HasPermissionAsync(TaskPermissions.Assign, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
            var task = await LockAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (task is null || !await CanReadAsync(task, cancellationToken).ConfigureAwait(false))
            {
                answer = PeopleResult.NotFound;
                return;
            }

            if (task.Status == TaskStatuses.Draft || !Machine.Open.Contains(task.Status))
            {
                answer = PeopleResult.Conflict(NotOpen);
                return;
            }

            if (refresh.RowVersion is { } v && v != task.RowVersion)
            {
                answer = PeopleResult.Conflict(Stale);
                return;
            }

            // The tasks that carry the assignees: the group's instances, or the task itself.
            var carriers = task.IsGroup
                ? await db.Set<WorkTask>().Where(t => t.ParentTaskId == task.Id).OrderBy(t => t.TaskNo).ToListAsync(cancellationToken).ConfigureAwait(false)
                : [task];
            var carrierIds = carriers.Select(c => c.Id).ToList();
            var ever = await db.Set<TaskAssignee>().AsNoTracking().Where(a => carrierIds.Contains(a.TaskId)).ToListAsync(cancellationToken).ConfigureAwait(false);
            var sources = ever.Where(a => a.AssignedVia is "team" or "department" && a.SourceId is not null).Select(a => new TaskAssigneeWrite(a.AssignedVia, a.SourceId)).Distinct().ToList();
            if (sources.Count == 0)
            {
                answer = PeopleResult.Conflict(RefreshNoGroups);
                return;
            }

            var expansion = await ExpandAsync(task, new TaskAssignment(sources, null), cancellationToken).ConfigureAwait(false);
            if (expansion.Refusal is not null)
            {
                answer = expansion.Refusal;
                return;
            }

            var known = ever.Select(a => a.EmploymentId).ToHashSet();
            var added = expansion.People.Where(p => !known.Contains(p.EmploymentId)).ToList();
            if (added.Count == 0)
            {
                answer = PeopleResult.Conflict(RefreshNothing);
                return;
            }

            var now = clock.UtcNow;
            var checkpoints = task.IsGroup && carriers.Count > 0
                ? await db.Set<TaskCheckpoint>().AsNoTracking().Where(c => c.TaskId == carriers[0].Id).OrderBy(c => c.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false)
                : [];
            var n = carriers.Count;
            var instances = new List<WorkTask>();
            foreach (var person in added)
            {
                if (task.IsGroup)
                {
                    var child = Instance(task, ++n, now);
                    db.Add(child);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    AddAssignee(child, person, now);
                    foreach (var c in checkpoints)
                    {
                        db.Add(new TaskCheckpoint
                        {
                            Id = Guid.CreateVersion7(now),
                            CompanyId = child.CompanyId,
                            TaskId = child.Id,
                            SortOrder = c.SortOrder,
                            Title = c.Title,
                            Required = c.Required,
                            EvidenceKinds = JsonDocument.Parse(c.EvidenceKinds.RootElement.GetRawText()),
                            CreatedAt = now,
                            CreatedBy = actor.UserId,
                            UpdatedAt = now,
                            UpdatedBy = actor.UserId,
                        });
                    }

                    TaskHistory.Add(db, child, "status", actor.UserId, now, now, now, TaskStatuses.Draft, TaskStatuses.Assigned, details: new { action = "refresh", group = task.Id });
                    TaskHistory.Raise(db, TaskNames.AssignedEvent, child, now, actor.UserId, new Dictionary<string, object?> { ["employment_ids"] = new[] { person.EmploymentId }, ["group_id"] = task.Id });
                    instances.Add(child);
                }
                else
                {
                    AddAssignee(task, person, now);
                }
            }

            if (!task.IsGroup)
            {
                TaskHistory.Add(db, task, "assignment", actor.UserId, now, now, now, details: new { refresh = true, added = added.Count });
                TaskHistory.Raise(db, TaskNames.AssignedEvent, task, now, actor.UserId, new Dictionary<string, object?> { ["employment_ids"] = added.Select(p => p.EmploymentId).ToArray() });
            }
            else
            {
                TaskHistory.Add(db, task, "assignment", actor.UserId, now, now, now, details: new { refresh = true, added = added.Count });
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Done, Body: new
            {
                taskId = task.Id,
                added = added.Select(p => new { p.EmploymentId, p.EmployeeNo, p.Via }),
                instances = instances.Select(i => new { id = i.Id, taskNo = i.TaskNo }),
            });
        }).ConfigureAwait(false);
        return answer!;
    }
}
