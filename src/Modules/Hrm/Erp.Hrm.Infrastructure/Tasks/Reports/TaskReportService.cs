using System.Linq.Expressions;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Tasks.Reports;

/// <summary>
/// The seven task reports of spec section 13A.2 (slice S1.67b item 14; FR-HRM-TFA-55 to -58, RPT-06; R-1055): task assignment and completion, overdue tasks, an employee's
/// task activity, departmental task performance, field activity by area, completion turnaround and review turnaround, read from the views <c>hrm.rpt_tfa_*</c> under the
/// permission <c>hrm.tasks.reports.read</c> and the data scope of the people the tasks are for. Every measure is a count, a rate of counts or a time between two recorded
/// moments (<see cref="TaskMeasures"/>); no report counts events or positions per person, and reports that name individuals (a grouping by employee, the overdue list and an
/// employee's activity) also need <c>hrm.tasks.analytics_individual</c> (TFA-57). The answer carries the definition of each measure (TFA-56).
/// </summary>
internal sealed class TaskReportService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ICallerAccess caller,
    IOrgStructure org,
    EmploymentApplier applier,
    Erp.Kernel.Contracts.Identity.IUserDirectory users) : ITaskReportService
{
    public const string GroupUnknown = "errors.hrm.report.group_unknown";
    public const string EmployeeRequired = "errors.hrm.task.report_employee_required";
    public const string TooLarge = "errors.hrm.task.report_too_large";
    public const string RangeInvalid = "errors.hrm.report.range_order";

    private const int MaxRows = 100_000;
    private const int MaxPage = 500;
    private const string Resource = "hrm.tasks.reports";

    private static readonly TaskStateMachine Machine = TaskModel.Machine;

    private static readonly Dictionary<string, TaskReportColumn[]> Columns = new(StringComparer.Ordinal)
    {
        [TaskReportCodes.AssignmentCompletion] = Cols("group", "assigned", "completed", "pending", "overdue", "rejected", "returned"),
        [TaskReportCodes.Overdue] = Cols("taskNo", "typeCode", "employeeNo", "status", "priority", "dueAt", "ageDays", "reviewerEmployeeNo"),
        [TaskReportCodes.EmployeeActivity] = Cols("taskNo", "kind", "fromStatus", "toStatus", "capturedAt", "workMinutes"),
        [TaskReportCodes.DepartmentPerformance] = Cols("group", "assigned", "completed", "onTimeRate", "reworkRate", "avgTurnaroundMinutes"),
        [TaskReportCodes.FieldActivityArea] = Cols("group", "tasks", "completed", "inside", "outside", "otherResults"),
        [TaskReportCodes.CompletionTurnaround] = Cols("group", "completed", "avgTurnaroundMinutes"),
        [TaskReportCodes.ReviewTurnaround] = Cols("group", "submissions", "decided", "returned", "avgDecisionMinutes", "avgReworkCycles"),
    };

    private DbContextScopeSource Source => new(db);

    private static TaskReportColumn[] Cols(params string[] names) => [.. names.Select(n => new TaskReportColumn(n, n, null))];

    public IReadOnlyList<TaskReportColumn>? ColumnsOf(string code) => Columns.GetValueOrDefault(code);

    public async Task<PeopleResult> RunAsync(string code, TaskReportQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var built = await BuildAsync(code, query, Math.Max(0, query.Offset ?? 0), Math.Clamp(query.Limit ?? 100, 1, MaxPage), cancellationToken).ConfigureAwait(false);
        if (built.Refusal is not null)
        {
            return built.Refusal;
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            code,
            group = built.Group,
            groups = TaskReportCodes.GroupsOf(code),
            columns = Columns[code].Select(c => c.Key),
            definitions = TaskMeasures.All.Select(m => new { m.Code, m.DefinitionKey }),
            total = built.Total,
            offset = Math.Max(0, query.Offset ?? 0),
            items = built.Rows,
        });
    }

    public async Task<(IReadOnlyList<JsonObject> Rows, int? Next)?> ReadRowsAsync(string code, TaskReportQuery query, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var built = await BuildAsync(code, query, Math.Max(0, offset), Math.Clamp(limit, 1, MaxPage), cancellationToken).ConfigureAwait(false);
        if (built.Refusal is not null)
        {
            return null;
        }

        var next = offset + built.Rows.Count < built.Total ? offset + built.Rows.Count : (int?)null;
        return (built.Rows, next);
    }

    // ------------------------------------------------------------------ the pipeline

    private sealed record Built(PeopleResult? Refusal, string? Group, int Total, List<JsonObject> Rows);

    private static Built Refused(PeopleResult refusal) => new(refusal, null, 0, []);

    private async Task<Built> BuildAsync(string code, TaskReportQuery q, int skip, int take, CancellationToken ct)
    {
        if (!TaskReportCodes.All.Contains(code, StringComparer.Ordinal))
        {
            return Refused(PeopleResult.NotFound);
        }

        if (!await permissions.HasPermissionAsync(TaskPermissions.ReportsRead, ct).ConfigureAwait(false))
        {
            return Refused(PeopleResult.Forbidden());
        }

        var individual = await permissions.HasPermissionAsync(TaskPermissions.AnalyticsIndividual, ct).ConfigureAwait(false);
        var groups = TaskReportCodes.GroupsOf(code);
        // Without a grouping the figures are by person only for somebody who sees the individuals of this company (S1.84c, R-2600); an employee and a reviewer are persons.
        var byPerson = individual && (q.CompanyId is null || await caller.CoversCompanyAsync(TaskPermissions.AnalyticsIndividual, q.CompanyId, ct).ConfigureAwait(false));
        var group = q.GroupBy is { Length: > 0 } g ? g : groups.Count > 0 ? (byPerson || !NamesPersons(groups[0]) ? groups[0] : groups[1]) : null;
        if (group is not null && !groups.Contains(group, StringComparer.Ordinal))
        {
            return Refused(PeopleResult.Fields(new Dictionary<string, string[]> { ["groupBy"] = [GroupUnknown] }));
        }

        // TFA-57: a report that names individuals is for the person's reporting line and authorised HR.
        var namesPeople = code is TaskReportCodes.Overdue or TaskReportCodes.EmployeeActivity || (group is not null && NamesPersons(group));
        if (namesPeople && !individual)
        {
            return Refused(PeopleResult.Forbidden());
        }

        var (from, to, zone, range) = await RangeAsync(q, ct).ConfigureAwait(false);
        if (range is not null)
        {
            return Refused(range);
        }

        var built = code switch
        {
            TaskReportCodes.Overdue => await OverdueAsync(q, skip, take, ct).ConfigureAwait(false),
            TaskReportCodes.EmployeeActivity => await ActivityAsync(q, from, to, skip, take, ct).ConfigureAwait(false),
            TaskReportCodes.AssignmentCompletion => Page(Aggregate(Months(await TaskRowsAsync(q, from, to, group == "employee", ct).ConfigureAwait(false), code, group!, zone), group!, AssignmentCompletion), skip, take),
            TaskReportCodes.DepartmentPerformance => Page(Aggregate(Months(await TaskRowsAsync(q, from, to, group == "employee", ct).ConfigureAwait(false), code, group!, zone), group!, DepartmentPerformance), skip, take),
            TaskReportCodes.CompletionTurnaround => Page(Aggregate(Months(await TaskRowsAsync(q, from, to, group == "employee", ct).ConfigureAwait(false), code, group!, zone), group!, CompletionTurnaround), skip, take),
            TaskReportCodes.FieldActivityArea => Page(await FieldAreaAsync(q, from, to, group!, ct).ConfigureAwait(false), skip, take),
            _ => Page(await ReviewTurnaroundAsync(q, from, to, group!, ct).ConfigureAwait(false), skip, take),
        };
        if (built.Refusal is not null)
        {
            return built;
        }

        await NamesAsync(built.Rows, group, ct).ConfigureAwait(false);
        return built with { Group = group };
    }

    private static Built Page(List<JsonObject> all, int skip, int take) => all is null
        ? new Built(PeopleResult.Invalid(TooLarge), null, 0, [])
        : new Built(null, null, all.Count, [.. all.Skip(skip).Take(take)]);

    private async Task<(DateTimeOffset? From, DateTimeOffset? To, TimeZoneInfo Zone, PeopleResult? Refusal)> RangeAsync(TaskReportQuery q, CancellationToken ct)
    {
        if (q.From is { } f && q.To is { } t && f > t)
        {
            return (null, null, TimeZoneInfo.Utc, PeopleResult.Fields(new Dictionary<string, string[]> { ["from"] = [RangeInvalid] }));
        }

        var company = q.CompanyId ?? await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => (Guid?)e.CompanyId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var zone = company is { } c ? await applier.ZoneAsync(c, ct).ConfigureAwait(false) : TimeZoneInfo.Utc;
        DateTimeOffset? from = q.From is { } a ? At(a, zone) : null;
        DateTimeOffset? to = q.To is { } b ? At(b.AddDays(1), zone) : null;
        return (from, to, zone, null);
    }

    private static DateTimeOffset At(DateOnly day, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    private static ScopeTarget<T> People<T>(Expression<Func<T, Guid?>> company, Expression<Func<T, Guid?>> employment, string resource = Resource)
        where T : class =>
        new(resource, new Dictionary<ScopeDimension, Expression<Func<T, Guid?>>> { [ScopeDimension.Company] = company, [ScopeDimension.Employment] = employment },
            new Dictionary<string, Expression<Func<T, string?>>>());

    // ------------------------------------------------------------------ the executive indicators (slice S1.69c, R-1390)

    /// <summary>
    /// The tasks created from <paramref name="from"/> to <paramref name="to"/> (company days) of the people in the data scope of <paramref name="resource"/>, one fact per task and assignee with the
    /// assignee's place and the task's state (the very query of the assignment and completion report; at most <see cref="MaxRows"/>, null when more: refused, never cut short).
    /// </summary>
    internal async Task<IReadOnlyList<ExecutiveTaskFact>?> ExecutiveTasksAsync(Guid? companyId, DateOnly from, DateOnly to, string resource, CancellationToken ct)
    {
        var q = new TaskReportQuery(companyId, from, to, null, null, null, null, null, null, null, null, null);
        var (start, end, _, _) = await RangeAsync(q, ct).ConfigureAwait(false);
        var rows = await (await TaskQueryAsync(q, start, end, ct, resource: resource).ConfigureAwait(false))
            .Select(r => new { r.EmploymentId, r.OrgUnitId, r.LocationId, r.Status, r.ClosureReason, r.DueAt })
            .Take(MaxRows + 1).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count > MaxRows)
        {
            return null;
        }

        var now = clock.UtcNow;
        return [.. rows.Select(r => new ExecutiveTaskFact(r.EmploymentId, r.OrgUnitId, r.LocationId,
            r.Status == TaskStatuses.Completed || (r.Status == TaskStatuses.Closed && r.ClosureReason == "completed_archived"),
            Machine.Open.Contains(r.Status), Machine.IsOverdue(r.Status, r.DueAt, now)))];
    }

    /// <summary>
    /// The task events from <paramref name="from"/> to <paramref name="to"/> of the people in the data scope of <paramref name="resource"/>, counted per assignee, place and result, so the executive
    /// floor counts the people behind them exactly; the counts never leave the server per person.
    /// </summary>
    internal async Task<IReadOnlyList<ExecutiveEventCell>> ExecutiveEventsAsync(Guid? companyId, DateOnly from, DateOnly to, string resource, CancellationToken ct)
    {
        var events = db.Database.SqlQueryRaw<EventRow>("select * from hrm.rpt_tfa_events").AsNoTracking();
        events = await scope.ApplyAsync(events, People<EventRow>(r => r.CompanyId, r => r.EmploymentId, resource), "read", Source, ct).ConfigureAwait(false);
        if (companyId is { } company)
        {
            events = events.Where(r => r.CompanyId == company);
        }

        events = events.Where(r => r.EventDate >= from && r.EventDate <= to);
        return await events.GroupBy(r => new { r.EmploymentId, r.OrgUnitId, r.LocationId, r.Result })
            .Select(g => new ExecutiveEventCell(g.Key.EmploymentId, g.Key.OrgUnitId, g.Key.LocationId, g.Key.Result, g.LongCount()))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ tasks by assignee

    /// <summary>The rows of a report in the caller's reach. One that names people shows only those the right to see individuals covers (TFA-57; S1.84c, R-2600).</summary>
    private async Task<IQueryable<T>> InReachAsync<T>(IQueryable<T> rows, ScopeTarget<T> people, bool named, CancellationToken ct)
        where T : class => named
            ? await scope.ApplyActionAsync(rows, people, TaskPermissions.AnalyticsIndividual, Source, ct).ConfigureAwait(false)
            : await scope.ApplyAsync(rows, people, "read", Source, ct).ConfigureAwait(false);

    private async Task<IQueryable<TaskRow>> TaskQueryAsync(TaskReportQuery q, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct, bool named = false, string resource = Resource)
    {
        var all = db.Database.SqlQueryRaw<TaskRow>("select * from hrm.rpt_tfa_tasks").AsNoTracking();
        var scoped = await InReachAsync(all, People<TaskRow>(r => r.CompanyId, r => r.EmploymentId, resource), named, ct).ConfigureAwait(false);
        if (q.CompanyId is { } company)
        {
            scoped = scoped.Where(r => r.CompanyId == company);
        }

        if (from is { } f)
        {
            scoped = scoped.Where(r => r.CreatedAt >= f);
        }

        if (to is { } t)
        {
            scoped = scoped.Where(r => r.CreatedAt < t);
        }

        if (q.UnitId is { } unit)
        {
            scoped = scoped.Where(r => r.OrgUnitId == unit);
        }

        if (q.BranchId is { } branch)
        {
            scoped = scoped.Where(r => r.BranchId == branch);
        }

        if (q.LocationId is { } location)
        {
            scoped = scoped.Where(r => (r.TaskLocationId ?? r.LocationId) == location);
        }

        if (q.TypeCode is { Length: > 0 } type)
        {
            scoped = scoped.Where(r => r.TypeCode == type);
        }

        if (q.EmploymentId is { } employment)
        {
            scoped = scoped.Where(r => r.EmploymentId == employment);
        }

        if (q.Search is { Length: > 0 } search)
        {
            var pattern = global::Erp.BuildingBlocks.Infrastructure.Persistence.ListSearch.Pattern(search.Trim());
            scoped = scoped.Where(r => EF.Functions.ILike(r.TaskNo, pattern) || EF.Functions.ILike(r.EmployeeNo, pattern));
        }

        return scoped;
    }

    /// <summary>The narrow columns every grouped report needs, read once (at most <see cref="MaxRows"/>; a larger set is refused, never cut short).</summary>
    private async Task<List<TaskFact>?> TaskRowsAsync(TaskReportQuery q, DateTimeOffset? from, DateTimeOffset? to, bool named, CancellationToken ct)
    {
        var rows = await (await TaskQueryAsync(q, from, to, ct, named).ConfigureAwait(false))
            .Select(r => new TaskFact(r.TaskId, r.EmploymentId, r.EmployeeNo, r.TypeCode, r.Status, r.ClosureReason, r.DueAt, r.AssignedAt, r.CompletedAt, r.ReworkCount,
                r.OrgUnitId, r.BranchId, r.TaskLocationId ?? r.LocationId, r.ManagerEmploymentId, r.CreatedAt, null))
            .Take(MaxRows + 1).ToListAsync(ct).ConfigureAwait(false);
        return rows.Count > MaxRows ? null : rows;
    }

    private sealed record TaskFact(Guid TaskId, Guid EmploymentId, string EmployeeNo, string TypeCode, string Status, string? ClosureReason, DateTimeOffset? DueAt, DateTimeOffset AssignedAt,
        DateTimeOffset? CompletedAt, int ReworkCount, Guid? UnitId, Guid? BranchId, Guid? LocationId, Guid? ManagerId, DateTimeOffset CreatedAt, string? Month)
    {
        public bool Completed => Status == TaskStatuses.Completed || (Status == TaskStatuses.Closed && ClosureReason == "completed_archived");

        public bool Rejected => Status == TaskStatuses.Rejected || (Status == TaskStatuses.Closed && ClosureReason == "rejected_closed");
    }

    private static bool NamesPersons(string group) => group is "employee" or "reviewer";

    /// <summary>
    /// The company month of each fact when the report is grouped by month (FR-HRM-TFA-55, R-3294): the month the task was made in the assignment report, the month it was
    /// completed in the completion report (only completed tasks count there).
    /// </summary>
    private static List<TaskFact>? Months(List<TaskFact>? facts, string code, string group, TimeZoneInfo zone)
    {
        if (facts is null || group != "month")
        {
            return facts;
        }

        static string Of(DateTimeOffset at, TimeZoneInfo z) => TimeZoneInfo.ConvertTime(at, z).ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        return code == TaskReportCodes.CompletionTurnaround
            ? [.. facts.Where(f => f.Completed && f.CompletedAt is not null).Select(f => f with { Month = Of(f.CompletedAt!.Value, zone) })]
            : [.. facts.Select(f => f with { Month = Of(f.CreatedAt, zone) })];
    }

    private static (string? Text, Guid? Id) KeyOf(TaskFact f, string group) => group switch
    {
        "month" => (f.Month, null),
        "employee" => (f.EmployeeNo, f.EmploymentId),
        "department" => (null, f.UnitId),
        "manager" => (null, f.ManagerId),
        "location" => (null, f.LocationId),
        "branch" => (null, f.BranchId),
        _ => (f.TypeCode, null),
    };

    private List<JsonObject> Aggregate(List<TaskFact>? facts, string group, Func<IReadOnlyList<TaskFact>, DateTimeOffset, JsonObject> measure)
    {
        if (facts is null)
        {
            return null!; // too large: Page() refuses it
        }

        var now = clock.UtcNow;
        var rows = new List<JsonObject>();
        foreach (var g in facts.GroupBy(f => KeyOf(f, group)).OrderBy(g => g.Key.Text, StringComparer.Ordinal).ThenBy(g => g.Key.Id))
        {
            var row = measure([.. g], now);
            row["group"] = g.Key.Text;
            row["groupId"] = g.Key.Id;
            rows.Add(row);
        }

        return rows;
    }

    private static JsonObject AssignmentCompletion(IReadOnlyList<TaskFact> g, DateTimeOffset now) => new()
    {
        ["assigned"] = g.Count,
        ["completed"] = g.Count(f => f.Completed),
        ["pending"] = g.Count(f => Machine.Open.Contains(f.Status)),
        ["overdue"] = g.Count(f => Machine.IsOverdue(f.Status, f.DueAt, now)),
        ["rejected"] = g.Count(f => f.Rejected),
        ["returned"] = g.Count(f => f.ReworkCount > 0),
    };

    private static JsonObject DepartmentPerformance(IReadOnlyList<TaskFact> g, DateTimeOffset now)
    {
        var completed = g.Where(f => f.Completed).ToList();
        var withDue = completed.Where(f => f.DueAt is not null && f.CompletedAt is not null).ToList();
        return new JsonObject
        {
            ["assigned"] = g.Count,
            ["completed"] = completed.Count,
            ["onTimeRate"] = TaskMeasures.Rate(withDue.Count(f => f.CompletedAt <= f.DueAt), withDue.Count),
            ["reworkRate"] = TaskMeasures.Rate(g.Count(f => f.ReworkCount > 0), g.Count),
            ["avgTurnaroundMinutes"] = TaskMeasures.Average([.. completed.Select(f => TaskMeasures.Minutes(f.AssignedAt, f.CompletedAt)).OfType<int>()]),
        };
    }

    private static JsonObject CompletionTurnaround(IReadOnlyList<TaskFact> g, DateTimeOffset now)
    {
        var completed = g.Where(f => f.Completed).ToList();
        return new JsonObject
        {
            ["completed"] = completed.Count,
            ["avgTurnaroundMinutes"] = TaskMeasures.Average([.. completed.Select(f => TaskMeasures.Minutes(f.AssignedAt, f.CompletedAt)).OfType<int>()]),
        };
    }

    // ------------------------------------------------------------------ overdue (a list, paged in the database)

    private async Task<Built> OverdueAsync(TaskReportQuery q, int skip, int take, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var open = Machine.Open.ToList();
        var query = (await TaskQueryAsync(q, null, null, ct, named: true).ConfigureAwait(false)).Where(r => r.DueAt != null && r.DueAt < now && open.Contains(r.Status));
        var total = await query.CountAsync(ct).ConfigureAwait(false);
        var rows = await query.OrderBy(r => r.DueAt).ThenBy(r => r.TaskNo).ThenBy(r => r.EmploymentId).Skip(skip).Take(take).ToListAsync(ct).ConfigureAwait(false);
        var reviewerIds = rows.Select(r => r.ReviewerEmploymentId).OfType<Guid>().Distinct().ToList();
        var reviewers = await db.Set<Employment>().AsNoTracking().Where(e => reviewerIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false);
        return new Built(null, null, total, [.. rows.Select(r => new JsonObject
        {
            ["taskNo"] = r.TaskNo,
            ["typeCode"] = r.TypeCode,
            ["employeeNo"] = r.EmployeeNo,
            ["status"] = r.Status,
            ["priority"] = r.Priority,
            ["dueAt"] = r.DueAt,
            ["ageDays"] = (int)Math.Floor((now - r.DueAt!.Value).TotalDays),
            ["reviewerEmployeeNo"] = r.ReviewerEmploymentId is { } rid ? reviewers.GetValueOrDefault(rid) : null,
        })]);
    }

    // ------------------------------------------------------------------ an employee's activity (a list, paged in the database)

    private async Task<Built> ActivityAsync(TaskReportQuery q, DateTimeOffset? from, DateTimeOffset? to, int skip, int take, CancellationToken ct)
    {
        if (q.EmploymentId is not { } employment)
        {
            return Refused(PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [EmployeeRequired] }));
        }

        var all = db.Database.SqlQueryRaw<ActivityRow>("select * from hrm.rpt_tfa_activity").AsNoTracking();
        var scoped = (await InReachAsync(all, People<ActivityRow>(r => r.CompanyId, r => r.EmploymentId), named: true, ct).ConfigureAwait(false)).Where(r => r.EmploymentId == employment);
        if (from is { } f)
        {
            scoped = scoped.Where(r => r.CapturedAt >= f);
        }

        if (to is { } t)
        {
            scoped = scoped.Where(r => r.CapturedAt < t);
        }

        var total = await scoped.CountAsync(ct).ConfigureAwait(false);
        var rows = await scoped.OrderByDescending(r => r.CapturedAt).ThenBy(r => r.TaskNo).Skip(skip).Take(take).ToListAsync(ct).ConfigureAwait(false);
        return new Built(null, null, total, [.. rows.Select(r => new JsonObject
        {
            ["taskNo"] = r.TaskNo,
            ["kind"] = r.Kind,
            ["fromStatus"] = r.FromStatus,
            ["toStatus"] = r.ToStatus,
            ["capturedAt"] = r.CapturedAt,
            ["workMinutes"] = r.WorkMinutes,
        })]);
    }

    // ------------------------------------------------------------------ field activity by area

    private async Task<List<JsonObject>> FieldAreaAsync(TaskReportQuery q, DateTimeOffset? from, DateTimeOffset? to, string group, CancellationToken ct)
    {
        var facts = await TaskRowsAsync(q, from, to, group == "employee", ct).ConfigureAwait(false);
        if (facts is null)
        {
            return null!;
        }

        // Tasks are counted once per task and place (a task with two assignees is one task of the place).
        var events = db.Database.SqlQueryRaw<EventRow>("select * from hrm.rpt_tfa_events").AsNoTracking();
        events = await InReachAsync(events, People<EventRow>(r => r.CompanyId, r => r.EmploymentId), group == "employee", ct).ConfigureAwait(false);
        if (q.CompanyId is { } company)
        {
            events = events.Where(r => r.CompanyId == company);
        }

        // event_date is already the company's day: the asked days themselves, never the UTC date of their local midnight (S1.69c, R-1409: east of UTC that dropped the last day).
        if (q.From is { } fromDay)
        {
            events = events.Where(r => r.EventDate >= fromDay);
        }

        if (q.To is { } toDay)
        {
            events = events.Where(r => r.EventDate <= toDay);
        }

        // never grouped by employee: the places are the task's location, the assignee's branch or unit.
        var results = (await events.Select(r => new { Task = r.TaskId, Place = group == "branch" ? r.BranchId : group == "department" ? r.OrgUnitId : (r.TaskLocationId ?? r.LocationId), r.Result })
            .Take(MaxRows + 1).ToListAsync(ct).ConfigureAwait(false));
        if (results.Count > MaxRows)
        {
            return null!;
        }

        var rows = new List<JsonObject>();
        foreach (var g in facts.GroupBy(f2 => KeyOf(f2, group).Id).OrderBy(x => x.Key))
        {
            var inPlace = results.Where(r => r.Place == g.Key).ToList();
            rows.Add(new JsonObject
            {
                ["group"] = null,
                ["groupId"] = g.Key,
                ["tasks"] = g.Select(x => x.TaskId).Distinct().Count(),
                ["completed"] = g.Where(x => x.Completed).Select(x => x.TaskId).Distinct().Count(),
                ["inside"] = inPlace.Count(r => r.Result == "inside"),
                ["outside"] = inPlace.Count(r => r.Result == "outside"),
                ["otherResults"] = inPlace.Count(r => r.Result is not ("inside" or "outside")),
            });
        }

        return rows;
    }

    // ------------------------------------------------------------------ review turnaround

    private async Task<List<JsonObject>> ReviewTurnaroundAsync(TaskReportQuery q, DateTimeOffset? from, DateTimeOffset? to, string group, CancellationToken ct)
    {
        var all = db.Database.SqlQueryRaw<SubmissionRow>("select * from hrm.rpt_tfa_submissions").AsNoTracking();
        var scoped = await InReachAsync(all, People<SubmissionRow>(r => r.CompanyId, r => r.EmploymentId), group == "reviewer", ct).ConfigureAwait(false);
        if (q.CompanyId is { } company)
        {
            scoped = scoped.Where(r => r.CompanyId == company);
        }

        if (from is { } f)
        {
            scoped = scoped.Where(r => r.SubmittedAt >= f);
        }

        if (to is { } t)
        {
            scoped = scoped.Where(r => r.SubmittedAt < t);
        }

        if (q.UnitId is { } unit)
        {
            scoped = scoped.Where(r => r.OrgUnitId == unit);
        }

        if (q.TypeCode is { Length: > 0 } type)
        {
            scoped = scoped.Where(r => r.TypeCode == type);
        }

        var rows = await scoped.Select(r => new { r.TaskId, r.TypeCode, r.RevisionNo, r.Status, r.SubmittedAt, r.DecidedAt, r.DecidedBy }).Take(MaxRows + 1).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count > MaxRows)
        {
            return null!;
        }

        var result = new List<JsonObject>();
        foreach (var g in rows.GroupBy(r => group == "reviewer" ? (Text: (string?)null, Id: r.DecidedBy) : (Text: r.TypeCode, Id: (Guid?)null)).OrderBy(g => g.Key.Text, StringComparer.Ordinal).ThenBy(g => g.Key.Id))
        {
            var decided = g.Where(r => r.DecidedAt is not null).ToList();
            var cycles = g.GroupBy(r => r.TaskId).Select(t => t.Max(r => r.RevisionNo) - 1).ToList();
            result.Add(new JsonObject
            {
                ["group"] = g.Key.Text,
                ["groupId"] = g.Key.Id,
                ["submissions"] = g.Count(),
                ["decided"] = decided.Count,
                ["returned"] = g.Count(r => r.Status == "returned"),
                ["avgDecisionMinutes"] = TaskMeasures.Average([.. decided.Select(r => TaskMeasures.Minutes(r.SubmittedAt, r.DecidedAt)).OfType<int>()]),
                ["avgReworkCycles"] = cycles.Count == 0 ? null : Math.Round(cycles.Sum(c => (decimal)c) / cycles.Count, 2, MidpointRounding.ToEven),
            });
        }

        return result;
    }

    // ------------------------------------------------------------------ names of units, branches, locations and managers

    private async Task NamesAsync(List<JsonObject> rows, string? group, CancellationToken ct)
    {
        if (rows.Count == 0 || group is null)
        {
            return;
        }

        var ids = rows.Select(r => r["groupId"]?.GetValue<Guid>()).OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        if (group is "department" or "branch" or "location")
        {
            var kind = group switch { "department" => OrgRecordKind.OrgUnit, "branch" => OrgRecordKind.Branch, _ => OrgRecordKind.Location };
            var names = (await org.FindAsync(kind, ids, ct).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Name.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en) ? en : r.Code);
            foreach (var r in rows)
            {
                r["group"] = r["groupId"]?.GetValue<Guid>() is { } id && names.TryGetValue(id, out var n) ? n : null;
            }
        }
        else if (group == "reviewer")
        {
            var names = await users.DisplayNamesAsync(ids, ct).ConfigureAwait(false);
            foreach (var r in rows)
            {
                r["group"] = r["groupId"]?.GetValue<Guid>() is { } id && names.TryGetValue(id, out var n) ? n : null;
            }
        }
        else if (group == "manager")
        {
            var names = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false);
            foreach (var r in rows)
            {
                r["group"] = r["groupId"]?.GetValue<Guid>() is { } id && names.TryGetValue(id, out var n) ? n : null;
            }
        }
    }
}

/// <summary>One task of one assignee for the executive indicators (slice S1.69c): the assignee and their place, and whether the task is completed, open or overdue.</summary>
internal sealed record ExecutiveTaskFact(Guid EmploymentId, Guid? UnitId, Guid? LocationId, bool Completed, bool Open, bool Overdue);

/// <summary>Task events of one assignee, their place and one location result (slice S1.69c).</summary>
internal sealed record ExecutiveEventCell(Guid EmploymentId, Guid? UnitId, Guid? LocationId, string Result, long Events);
