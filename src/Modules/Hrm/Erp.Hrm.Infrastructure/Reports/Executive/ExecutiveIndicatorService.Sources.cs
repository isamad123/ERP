using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Reports;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance.Reports;
using Erp.Hrm.Infrastructure.Leave.Reports;
using Erp.Hrm.Infrastructure.Tasks.Reports;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Reports.Executive;

/// <summary>
/// The evaluators of the executive indicators (slice S1.69c item 12; R-1392). Each one asks the existing scoped query of the list behind its figure for the people of the caller's executive scope
/// (resource <c>hrm.executive_dashboard</c>) and answers facts: who (an employment, or a number of people already counted), where (unit and location) and the measured values. Nothing here reads a
/// name, a position or an amount other than the pay totals of a caller who may read every one of them.
/// </summary>
internal sealed partial class ExecutiveIndicatorService
{
    private static readonly string[] FinalRun = ["locked", "paid", "posted", "closed"];
    private static readonly string[] PaidToday = ["active", "on_notice"];

    /// <summary>The leave type unit counted in hours (<c>hrm.leave_types.unit</c>: day, half_day, hour).</summary>
    private const string HourUnit = "hour";

    /// <summary>The employments of the caller's executive scope (company and employment are enough: a unit, branch or subtree scope resolves to employments, R-1390).</summary>
    private static readonly ScopeTarget<Employment> ExecutiveEmployments = new(
        ExecutivePermissions.Resource,
        new Dictionary<ScopeDimension, System.Linq.Expressions.Expression<Func<Employment, Guid?>>> { [ScopeDimension.Company] = e => e.CompanyId, [ScopeDimension.Employment] = e => e.Id },
        new Dictionary<string, System.Linq.Expressions.Expression<Func<Employment, string?>>>());

    private readonly Dictionary<string, Evaluated> _evaluated = new(StringComparer.Ordinal);

    /// <summary>The monthly muster's rows of the request's period, read once for absenteeism and field activity (one view per request).</summary>
    private IReadOnlyList<MonthlyFact>? _monthly;

    private async Task<IReadOnlyList<MonthlyFact>> MonthlyRowsAsync(ViewOf v, CancellationToken ct) =>
        _monthly ??= await Attendance().ExecutiveMonthlyAsync(v.Query.CompanyId, v.From, v.To, ExecutivePermissions.Resource, ct).ConfigureAwait(false);

    /// <summary>
    /// What an evaluator answers: the facts; or why the figure is not available; the categories a tile lists (grades, employee types, leave types) as a function of the placed facts and the
    /// floor; the monthly series of the trend. <c>About</c> says of the facts that are shown what stands behind them; <c>ByCurrency</c> holds the facts of each currency when there is more than one, which
    /// are never added up (<c>Unavailable</c> says so).
    /// </summary>
    private sealed record Evaluated(
        IReadOnlyList<ExecutiveFact> Facts, string? Unavailable = null, Func<IReadOnlyList<ExecutiveFact>, int, object>? Categories = null, object? Series = null,
        Func<IReadOnlyList<ExecutiveFact>, object>? About = null, IReadOnlyList<(string Currency, List<ExecutiveFact> Facts)>? ByCurrency = null);

    private static readonly Dictionary<string, decimal> NoValues = [];

    private static Evaluated Missing(string reason) => new([], reason);

    private async Task<Evaluated> EvaluateAsync(ExecutiveIndicator entry, ViewOf v, CancellationToken ct)
    {
        var key = entry.Source + "/" + entry.Measure;
        if (_evaluated.TryGetValue(key, out var known))
        {
            return known;
        }

        var answer = (entry.Source, entry.Measure) switch
        {
            ("hr.employees", "headcount") => Headcount(v),
            ("hr.employees", "distribution") => Distribution(v),
            ("hr.status", "active_inactive") => await ActiveInactiveAsync(v, ct).ConfigureAwait(false),
            ("hr.trend", "monthly_series") => await TrendAsync(v, ct).ConfigureAwait(false),
            ("attendance.today", "classification") => await TodayAsync(v, ct).ConfigureAwait(false),
            ("attendance.monthly", "absence_late") => await MonthlyAsync(v, ct).ConfigureAwait(false),
            ("leave.balances", "utilisation") => await LeaveAsync(v, ct).ConfigureAwait(false),
            ("tasks.assignments", "completion") => await TasksAsync(v, ct).ConfigureAwait(false),
            ("field.activity", "field_days_events") => await FieldAsync(v, ct).ConfigureAwait(false),
            ("pay.results", "pay_totals") => await PayAsync(v, ct).ConfigureAwait(false),
            _ => Missing(Reasons.Unavailable), // the registry refuses an entry without an evaluator at start-up
        };
        _evaluated[key] = answer;
        return answer;
    }

    private static Dictionary<string, decimal> One(string name, decimal value) => new(StringComparer.Ordinal) { [name] = value };

    // ------------------------------------------------------------------ the employee master

    /// <summary>Headcount: the employees of the employee master as of today (employed today, the assignment in force today; FR-HRM-GHR-03), counted per place.</summary>
    private static Evaluated Headcount(ViewOf v) =>
        new([.. v.People.Select(c => new ExecutiveFact(null, c.People, c.UnitId, c.LocationId, One("people", c.People)))]);

    /// <summary>Distribution: the same people by grade and by employee type; a grade or type of fewer people than the floor shows no number (R-1393).</summary>
    private static Evaluated Distribution(ViewOf v)
    {
        var facts = v.People.Select(c => new ExecutiveFact(null, c.People, c.UnitId, c.LocationId, new Dictionary<string, decimal>(StringComparer.Ordinal)
        {
            ["people"] = c.People,
            ["grade:" + (c.GradeCode ?? string.Empty)] = c.People,
            ["type:" + c.EmployeeType] = c.People,
        })).ToList();
        return new(facts, Categories: (placed, floor) =>
        {
            var sums = ExecutiveRules.Sum(placed);
            object Of(string prefix) => ExecutiveRules.Suppress(
                    [.. sums.Where(s => s.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(s => ((string?)s.Key[prefix.Length..], (long)s.Value, One("people", s.Value)))
                        .OrderByDescending(g => g.Item2).ThenBy(g => g.Item1, StringComparer.Ordinal)], floor)
                .Select(g => new { key = g.Key is { Length: > 0 } k ? k : null, people = g.People, suppressed = g.Suppressed }).ToList();
            return new { byGrade = Of("grade:"), byEmployeeType = Of("type:") };
        });
    }

    /// <summary>Active and inactive: today's employees by status (active, on notice) and the people who left in the period (the movements report's exits).</summary>
    private async Task<Evaluated> ActiveInactiveAsync(ViewOf v, CancellationToken ct)
    {
        var facts = v.People.Select(c => new ExecutiveFact(null, c.People, c.UnitId, c.LocationId, One(c.Status == "active" ? "active" : "onNotice", c.People))).ToList();
        var moves = await Hr().ExecutiveMovementsAsync(v.Query.CompanyId, v.From, v.To, ExecutivePermissions.Resource, ct).ConfigureAwait(false);
        facts.AddRange(moves.Where(m => m.Movement == HrReportKinds.Exit).Select(m => new ExecutiveFact(null, m.People, m.UnitId, m.LocationId, One("left", m.People))));
        return new(facts);
    }

    /// <summary>The trend: headcount at the end of each of the last twelve months (today for this month), joiners and leavers of each month; a month of fewer people than the floor shows nothing.
    /// The series is of one whole company (<see cref="ViewOf.Whole"/>).</summary>
    private async Task<Evaluated> TrendAsync(ViewOf v, CancellationToken ct)
    {
        var hr = Hr();
        var months = ExecutiveRules.Months(new DateOnly(v.Today.Year, v.Today.Month, 1).AddMonths(-11), v.Today, 12);
        var moves = await hr.ExecutiveMovementsAsync(v.Query.CompanyId, months[0].First, v.Today, ExecutivePermissions.Resource, ct).ConfigureAwait(false);
        var spans = await hr.ExecutiveSpansAsync(v.Query.CompanyId, months[0].Last, v.Today, ExecutivePermissions.Resource, ct).ConfigureAwait(false);
        var series = new List<object>();
        var facts = new List<ExecutiveFact>();
        foreach (var (first, last) in months)
        {
            var end = last < v.Today ? last : v.Today;
            var people = end == v.Today
                ? [.. v.People.Select(c => new ExecutiveFact(null, c.People, c.UnitId, c.LocationId, One("people", c.People)))]
                : spans.Where(r => HrReportService.EmployedOn(r, end)).Select(r => new ExecutiveFact(null, 1, r.UnitId, r.LocationId, One("people", 1))).ToList();
            var monthMoves = moves.Where(m => m.Year == first.Year && m.Month == first.Month)
                .Select(m => new ExecutiveFact(null, 0, m.UnitId, m.LocationId, One(m.Movement == HrReportKinds.Joiner ? "joiners" : "leavers", m.People))).ToList();
            var count = ExecutiveRules.People(people);
            var moved = ExecutiveRules.Sum(monthMoves);
            var shown = ExecutiveRules.Shown(count, v.Floor, moved);
            series.Add(new
            {
                month = first.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                asOf = end,
                people = shown ? count : (long?)null,
                joiners = shown ? moved.GetValueOrDefault("joiners") : (decimal?)null,
                leavers = shown ? moved.GetValueOrDefault("leavers") : (decimal?)null,
                suppressed = !shown,
            });
            if (end == v.Today)
            {
                facts.AddRange(people);
            }

            facts.AddRange(monthMoves);
        }

        // The months are one answer per company (R-1399): offered only for one whole company, never inside a place or across companies, where one series less another would reach a small group.
        return new(facts, Series: v.Whole ? series : null);
    }

    // ------------------------------------------------------------------ attendance

    /// <summary>Attendance today: the attendance dashboard's one classification of the people of the executive scope (the same rules as the dashboard and the team page).</summary>
    private async Task<Evaluated> TodayAsync(ViewOf v, CancellationToken ct)
    {
        var people = await scope.ApplyAsync(db.Set<Employment>().AsNoTracking(), ExecutiveEmployments, "read", new DbContextScopeSource(db), ct).ConfigureAwait(false);
        if (v.Query.CompanyId is { } company)
        {
            people = people.Where(e => e.CompanyId == company);
        }

        var day = await services.GetRequiredServiceOf<ITeamDayClassifier>().ClassifyAsync(people, ct).ConfigureAwait(false);
        return new([.. day.Select(p => new ExecutiveFact(p.EmploymentId, 1, p.UnitId, p.LocationId, new Dictionary<string, decimal>(StringComparer.Ordinal)
        {
            ["scheduled"] = p.Status == DashboardStatuses.NotScheduled ? 0 : 1,
            ["present"] = p.Status is DashboardStatuses.Present or DashboardStatuses.Late ? 1 : 0,
            ["late"] = p.Status == DashboardStatuses.Late ? 1 : 0,
            ["absent"] = p.Status == DashboardStatuses.Absent ? 1 : 0,
            ["onLeave"] = p.Status == DashboardStatuses.OnLeave ? 1 : 0,
            ["onDuty"] = p.Status == DashboardStatuses.OnDuty ? 1 : 0,
            ["notYetPunched"] = p.Status == DashboardStatuses.NotYetPunched ? 1 : 0,
        }))]);
    }

    /// <summary>
    /// Absenteeism and late arrivals over the period, from the monthly muster's rows: working days are every day with a result other than holiday or weekly off (present, late, half day,
    /// absent, on leave, on duty, incomplete); attended days are present, late and half days. Each person counts once however many months they appear in.
    /// </summary>
    private async Task<Evaluated> MonthlyAsync(ViewOf v, CancellationToken ct)
    {
        var rows = await MonthlyRowsAsync(v, ct).ConfigureAwait(false);
        return new([.. rows.Select(r => new ExecutiveFact(r.EmploymentId, 1, r.UnitId, r.LocationId, new Dictionary<string, decimal>(StringComparer.Ordinal)
        {
            ["workingDays"] = r.Present + r.Late + r.Half + r.Absent + r.Leave + r.Duty + r.Incomplete,
            ["absentDays"] = r.Absent,
            ["attendedDays"] = r.Present + r.Late + r.Half,
            ["lateDays"] = r.Late,
            ["halfDays"] = r.Half,
        }))]);
    }

    /// <summary>
    /// Field workforce activity over the period's whole months (the muster's, R-1409): field-duty days from the monthly muster and task events by location result (inside, outside, other) where field tasks are licensed. Counts of
    /// activity, never a measure of a person's productivity (TFA-56, RPT-10).
    /// </summary>
    private async Task<Evaluated> FieldAsync(ViewOf v, CancellationToken ct)
    {
        var rows = await MonthlyRowsAsync(v, ct).ConfigureAwait(false);
        var facts = rows.Select(r => new ExecutiveFact(r.EmploymentId, 1, r.UnitId, r.LocationId, One("fieldDutyDays", r.Duty))).ToList();
        var tasks = services.GetService(typeof(ITaskReportService)) as TaskReportService;
        if (tasks is not null && await licences.IsLicensedAsync(TaskNames.Entitlement, ct).ConfigureAwait(false))
        {
            foreach (var e in await tasks.ExecutiveEventsAsync(v.Query.CompanyId, v.MonthFrom, v.MonthTo, ExecutivePermissions.Resource, ct).ConfigureAwait(false))
            {
                facts.Add(new ExecutiveFact(e.EmploymentId, 1, e.UnitId, e.LocationId, new Dictionary<string, decimal>(StringComparer.Ordinal)
                {
                    ["taskEvents"] = e.Events,
                    ["inside"] = e.Result == "inside" ? e.Events : 0,
                    ["outside"] = e.Result == "outside" ? e.Events : 0,
                }));
            }
        }

        return new(facts);
    }

    // ------------------------------------------------------------------ leave and tasks

    /// <summary>Leave utilisation of the leave years in force (R-3221: each company's and leave type's own, as the HR dashboard's leave tile): leave used against leave added, by leave type and unit of measure.</summary>
    private async Task<Evaluated> LeaveAsync(ViewOf v, CancellationToken ct)
    {
        if (services.GetService(typeof(ILeaveReportService)) is not LeaveReportService leave)
        {
            return Missing(Reasons.Unavailable);
        }

        if (await leave.QuantitiesClosedAsync(ct).ConfigureAwait(false))
        {
            return Missing(Reasons.Unavailable); // R-3202
        }

        var (use, people) = await leave.ExecutiveBalancesAsync(v.Query.CompanyId, ExecutivePermissions.Resource, ct).ConfigureAwait(false);
        var facts = people.Select(p => new ExecutiveFact(null, p.People, p.UnitId, p.LocationId, new Dictionary<string, decimal>(StringComparer.Ordinal))).ToList();
        // The totals are days (day and half-day types); hours are never added to days (R-1409): an hour-based type appears only in its own row of the leave types.
        facts.AddRange(use.Select(u => new ExecutiveFact(null, 0, u.UnitId, u.LocationId, new Dictionary<string, decimal>(StringComparer.Ordinal)
        {
            ["added"] = u.Unit == HourUnit ? 0 : u.Added,
            ["used"] = u.Unit == HourUnit ? 0 : u.Used,
            [$"type:{u.LeaveTypeCode}|{u.Unit}:people"] = u.People,
            [$"type:{u.LeaveTypeCode}|{u.Unit}:added"] = u.Added,
            [$"type:{u.LeaveTypeCode}|{u.Unit}:used"] = u.Used,
        })));
        return new(facts, Categories: (placed, floor) =>
        {
            var sums = ExecutiveRules.Sum(placed);
            var types = sums.Keys.Where(k => k.StartsWith("type:", StringComparison.Ordinal) && k.EndsWith(":people", StringComparison.Ordinal))
                .Select(k => k[5..^7]).Distinct(StringComparer.Ordinal).ToList();
            var groups = ExecutiveRules.Suppress(
                [.. types.Select(t => ((string?)t, (long)sums[$"type:{t}:people"], new Dictionary<string, decimal>(StringComparer.Ordinal) { ["added"] = sums[$"type:{t}:added"], ["used"] = sums[$"type:{t}:used"] }))
                    .OrderByDescending(g => g.Item2).ThenBy(g => g.Item1, StringComparer.Ordinal)], floor);
            return new
            {
                byLeaveType = groups.Select(g => new
                {
                    leaveTypeCode = g.Key![..g.Key!.IndexOf('|', StringComparison.Ordinal)],
                    unit = g.Key![(g.Key!.IndexOf('|', StringComparison.Ordinal) + 1)..],
                    people = g.People,
                    suppressed = g.Suppressed,
                    added = g.Values is null ? null : ExecutiveRules.Exact(g.Values["added"]),
                    used = g.Values is null ? null : ExecutiveRules.Exact(g.Values["used"]),
                    utilisation = g.Values is null ? null : ExecutiveRules.Percent(g.Values["used"], g.Values["added"]),
                }).ToList(),
            };
        });
    }

    /// <summary>Task completion of the tasks created in the period: assigned, completed, open and overdue (the assignment and completion report's own rules), per assignee.</summary>
    private async Task<Evaluated> TasksAsync(ViewOf v, CancellationToken ct)
    {
        if (services.GetService(typeof(ITaskReportService)) is not TaskReportService tasks)
        {
            return Missing(Reasons.Unavailable);
        }

        var facts = await tasks.ExecutiveTasksAsync(v.Query.CompanyId, v.From, v.To, ExecutivePermissions.Resource, ct).ConfigureAwait(false);
        if (facts is null)
        {
            return Missing(Reasons.TooLarge);
        }

        return new([.. facts.Select(f => new ExecutiveFact(f.EmploymentId, 1, f.UnitId, f.LocationId, new Dictionary<string, decimal>(StringComparer.Ordinal)
        {
            ["assigned"] = 1,
            ["completed"] = f.Completed ? 1 : 0,
            ["open"] = f.Open ? 1 : 0,
            ["overdue"] = f.Overdue ? 1 : 0,
        }))]);
    }

    // ------------------------------------------------------------------ compensation (item 14)

    /// <summary>
    /// Pay totals of the newest finished regular run of every pay group in view (R-1395, R-3549; WSP-33, GHR-06): the results of the people of the executive scope, each person once, offered only when the
    /// caller may read every result that is added up, by the pay results' own data scope and the salary class of field security (the payroll reports' rule), never the readable part passed off as the whole.
    /// The answer says which pay periods are added up and which pay groups have no finished payroll yet. Exact decimals; one figure for each currency, never a sum of different ones.
    /// </summary>
    private async Task<Evaluated> PayAsync(ViewOf v, CancellationToken ct)
    {
        var source = new DbContextScopeSource(db);
        var people = (await scope.ApplyAsync(db.Set<Employment>().AsNoTracking(), ExecutiveEmployments, "read", source, ct).ConfigureAwait(false)).Select(e => e.Id);
        var companies = v.Query.CompanyId is { } one ? [one] : v.People.Select(p => p.CompanyId).Distinct().ToList();
        var finished = await (from r in db.Set<PayRun>().AsNoTracking()
                              join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                              where companies.Contains(r.CompanyId) && r.Kind == PayRunKinds.Regular && FinalRun.Contains(r.Status)
                              select new ExecutivePayRun(r.Id, r.CompanyId, r.PayGroupId, p.StartDate, p.EndDate, r.CurrencyCode, r.CreatedAt)).ToListAsync(ct).ConfigureAwait(false);
        if (finished.Count == 0)
        {
            return Missing(Reasons.NoData);
        }

        // Who belongs to which pay group today: everybody of the companies (a group in use), and the people in view (a group of theirs without a finished payroll).
        var members = from a in db.Set<EmploymentAssignment>().AsNoTracking()
                      join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                      where companies.Contains(e.CompanyId) && a.PayGroupId != null && PaidToday.Contains(e.Status) && a.ValidFrom <= v.Today && (a.ValidTo == null || a.ValidTo > v.Today)
                      select new { a.EmploymentId, e.CompanyId, PayGroup = a.PayGroupId!.Value, a.OrgUnitId, a.LocationId };
        var inUse = (await members.Select(m => m.PayGroup).Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var runs = ExecutivePayRules.Newest(finished, inUse).ToDictionary(r => r.Run);
        var runIds = runs.Keys.ToList();
        var inView = db.Set<PayResult>().AsNoTracking().Where(r => runIds.Contains(r.PayRunId) && people.Contains(r.EmploymentId));
        var counted = ExecutivePayRules.OncePerPerson(await inView.Select(r => new { r.Id, r.EmploymentId, r.PayRunId }).ToListAsync(ct).ConfigureAwait(false), r => r.EmploymentId, r => runs[r.PayRunId]);
        if (counted.Count == 0)
        {
            return Missing(Reasons.NoData);
        }

        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", source, ct).ConfigureAwait(false);
        var readable = await (await scope.ApplyAsync(inView, PayResultAccess.Scope, "read", source, ct).ConfigureAwait(false))
            .Where(plan.RowsWhere("gross", FieldAccessLevel.ReadOnly)).Where(plan.RowsWhere("net", FieldAccessLevel.ReadOnly)).Where(plan.RowsWhere("employer_cost", FieldAccessLevel.ReadOnly))
            .Select(r => new { r.Id, r.EmploymentId, r.PayRunId, r.Gross, r.Net, r.EmployerCost }).ToDictionaryAsync(r => r.Id, ct).ConfigureAwait(false);
        if (counted.Any(r => !readable.ContainsKey(r.Id)))
        {
            return Missing(Reasons.SalaryClass); // not every result in view is readable with the salary class: no figure, the tile is not offered
        }

        // S1.82a (R-2177): the month's net before "already paid": what was paid early is pay of the month, not a smaller net.
        var early = await Payroll.EarlySalary.EarlySalaryLedger.TakenByRunsAsync(db, runIds, ct).ConfigureAwait(false);
        var ids = counted.Select(r => r.EmploymentId).ToList();
        var assignments = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => ids.Contains(a.EmploymentId))
            .Select(a => new { a.EmploymentId, a.ValidFrom, a.ValidTo, a.OrgUnitId, a.LocationId }).ToListAsync(ct).ConfigureAwait(false);
        var byPerson = assignments.ToLookup(a => a.EmploymentId);
        var runOf = counted.ToDictionary(r => r.EmploymentId, r => runs[r.PayRunId]);
        var facts = counted.Select(r =>
        {
            var pay = readable[r.Id];
            var end = runs[r.PayRunId].End;
            var place = byPerson[r.EmploymentId].Where(a => a.ValidFrom <= end && (a.ValidTo == null || a.ValidTo > end)).OrderByDescending(a => a.ValidFrom).FirstOrDefault()
                ?? byPerson[r.EmploymentId].OrderByDescending(a => a.ValidFrom).FirstOrDefault();
            return new ExecutiveFact(r.EmploymentId, 1, place?.OrgUnitId, place?.LocationId, new Dictionary<string, decimal>(StringComparer.Ordinal)
            {
                ["gross"] = pay.Gross,
                ["net"] = pay.Net + early.GetValueOrDefault(r.Id),
                ["employerCost"] = pay.EmployerCost,
            });
        }).ToList();

        // The pay groups of the people in view, inside the place asked for (R-3583), without a finished payroll. A company with fewer people in view than the floor is named nowhere, not even by a pay group (R-1399).
        var paidGroups = finished.Select(r => r.PayGroup).ToHashSet();
        var waiting = (await members.Where(m => people.Contains(m.EmploymentId)).GroupBy(m => new { m.CompanyId, m.PayGroup, m.OrgUnitId, m.LocationId })
                .Select(g => new { g.Key.CompanyId, g.Key.PayGroup, g.Key.OrgUnitId, g.Key.LocationId, People = g.LongCount() }).ToListAsync(ct).ConfigureAwait(false))
            .Where(g => !paidGroups.Contains(g.PayGroup) && v.InPlace(new ExecutiveFact(null, g.People, g.OrgUnitId, g.LocationId, NoValues)))
            .GroupBy(g => (g.CompanyId, g.PayGroup)).Select(g => new ExecutiveUnpaidGroup(g.Key.CompanyId, g.Key.PayGroup, g.Sum(x => x.People))).ToList();
        var waitingIds = waiting.Select(g => g.PayGroup).ToList();
        var names = await db.Set<PayGroup>().AsNoTracking().Where(g => waitingIds.Contains(g.Id)).Select(g => new { g.Id, g.Code, g.NameI18n }).ToDictionaryAsync(g => g.Id, ct).ConfigureAwait(false);
        var companiesInView = companies.Where(c => v.People.Where(p => p.CompanyId == c).Sum(p => p.People) >= v.Floor).ToHashSet();

        object About(IReadOnlyList<ExecutiveFact> shown)
        {
            var behind = shown.Select(f => runOf[f.EmploymentId!.Value]).DistinctBy(r => r.Run).ToList();
            var visible = behind.Select(r => r.Company).Concat(companiesInView).ToHashSet();
            var (named, smaller) = ExecutivePayRules.Unpaid(waiting.Where(g => visible.Contains(g.Company)), v.Floor);
            var currencies = behind.Select(r => r.Currency).Distinct(StringComparer.Ordinal).ToList();
            return new
            {
                currency = currencies.Count == 1 ? currencies[0] : null,
                periods = behind.Select(r => (r.Start, r.End)).Distinct().OrderBy(p => p.End).ThenBy(p => p.Start).Select(p => new { from = p.Start, to = p.End }).ToList(),
                periodEnds = behind.Select(r => r.End).Distinct().OrderBy(d => d).ToList(),
                notYetPaid = named.Select(g => new { companyId = g.Company, code = names[g.PayGroup].Code, name = names[g.PayGroup].NameI18n.RootElement }).ToList(),
                smallNotYetPaid = smaller,
            };
        }

        // Amounts of different currencies are never added up (R-1395): each currency is a figure of its own.
        var byCurrency = facts.GroupBy(f => runOf[f.EmploymentId!.Value].Currency, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => (g.Key, g.ToList())).ToList();
        return byCurrency.Count > 1 ? new([], Reasons.MixedCurrency, About: About, ByCurrency: byCurrency) : new(facts, About: About);
    }

    private AttendanceReportService Attendance() => (AttendanceReportService)services.GetRequiredServiceOf<IAttendanceReportService>();
}
