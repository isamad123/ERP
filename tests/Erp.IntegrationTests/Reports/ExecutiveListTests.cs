#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tasks;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Reports;

/// <summary>
/// "A count equals its list" for every tile of the executive workspace (slice S1.69c, review finding M3; FR-HRM-WSP-27, RPT-08, RPT-10; R-1390, R-1392): each tile, taken by a caller for one
/// company and one period, equals the totals of the list behind it read by the same caller through that list's own endpoint for the same company and period. Absenteeism and field-duty days
/// against the monthly muster, leave utilisation against the leave balance summary, active and inactive against the employee master by status and the movements' exits, department headcount
/// and distribution against the employee master grouped here, task completion against the assignment and completion report, task events against the field activity by area report; and
/// absenteeism once more for an executive whose scope is one department against the muster read by a reader with the same department scope. Company dates come from the harness clock in
/// Asia/Karachi.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ExecutiveListTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Exec = "/api/hrm/executive";
    private static readonly HashSet<string> Licensed = [];
    private static readonly SemaphoreSlim LicenceGate = new(1, 1);
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => ReportOrg.Iso(d);

    private static async Task<JsonElement> OkAsync(AccessHarness h, Guid user, string path)
    {
        var answer = await h.GetAsync(user, path, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, path + " " + answer.Body);
        return answer.Json.Clone();
    }

    private static List<JsonElement> Items(JsonElement report) => [.. report.GetProperty("items").EnumerateArray().Select(i => i.Clone())];

    private static long Sum(IEnumerable<JsonElement> rows, string name) => rows.Sum(r => r.GetProperty(name).GetInt64());

    private static decimal SumDecimal(IEnumerable<JsonElement> rows, string name) => rows.Sum(r => r.GetProperty(name).GetDecimal());

    /// <summary>One value of a tile, read from its exact decimal text.</summary>
    private static decimal Value(JsonElement tile, string name) => decimal.Parse(tile.GetProperty("values").GetProperty(name).GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);

    /// <summary>The tile of <paramref name="code"/> asked alone for one company and period; it must be shown whole (available, not suppressed, nobody left out).</summary>
    private static async Task<JsonElement> TileAsync(AccessHarness h, Guid user, Guid company, string code, DateOnly from, DateOnly to)
    {
        var dashboard = await OkAsync(h, user, $"{Exec}/dashboard?companyId={company}&from={Iso(from)}&to={Iso(to)}&codes={code}");
        var tile = Assert.Single(dashboard.GetProperty("tiles").EnumerateArray());
        Assert.Equal(code, tile.GetProperty("code").GetString());
        Assert.True(tile.GetProperty("available").GetBoolean(), tile.GetRawText());
        Assert.False(tile.GetProperty("suppressed").GetBoolean(), tile.GetRawText());
        Assert.False(tile.GetProperty("partial").GetBoolean(), tile.GetRawText());
        return tile.Clone();
    }

    /// <summary>
    /// The company's small-group floor set to the lowest value (2) by a tenant administrator and approved by a second one (the setting is held, R-1402), so groups of two or more people show
    /// their figures.
    /// </summary>
    private static async Task FloorOfTwoAsync(AccessHarness h, Guid company)
    {
        var admin = await h.UserAsync(Ct, null, "tenant_admin");
        var set = await h.PutAsync(admin, "/api/cfg/settings/hrm.exec.min_group_size", new { layer = "company", scopeId = company, value = 2, reason = "test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.Accepted, set.Body);
        var approved = await h.PostAsync(await h.UserAsync(Ct, null, "tenant_admin"), $"/api/iam/maker-checker-requests/{set.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "test" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    /// <summary>The monthly muster of the company and period (every row on one page).</summary>
    private static async Task<List<JsonElement>> MusterAsync(AccessHarness h, Guid user, Guid company, DateOnly from, DateOnly to)
    {
        var muster = await OkAsync(h, user, $"/api/hrm/attendance/reports/muster_monthly?companyId={company}&from={Iso(from)}&to={Iso(to)}&limit=500");
        Assert.False(muster.GetProperty("more").GetBoolean());
        return Items(muster);
    }

    /// <summary>The absenteeism tile equals the monthly muster's rows: working days are every day with a result other than holiday or weekly off, attended days present, late and half days.</summary>
    private static void AbsenteeismEqualsMuster(JsonElement tile, List<JsonElement> rows)
    {
        var present = Sum(rows, "presentDays");
        var late = Sum(rows, "lateDays");
        var half = Sum(rows, "halfDays");
        var absent = Sum(rows, "absentDays");
        var working = present + late + half + absent + Sum(rows, "leaveDays") + Sum(rows, "dutyDays") + Sum(rows, "incompleteDays");
        Assert.Equal(absent, Value(tile, "absentDays"));
        Assert.Equal(late, Value(tile, "lateDays"));
        Assert.Equal(half, Value(tile, "halfDays"));
        Assert.Equal(present + late + half, Value(tile, "attendedDays"));
        Assert.Equal(working, Value(tile, "workingDays"));
        Assert.Equal(rows.Select(r => r.GetProperty("employmentId").GetGuid()).Distinct().LongCount(), tile.GetProperty("people").GetInt64());
    }

    // ------------------------------------------------------------------ attendance: absenteeism and field-duty days against the monthly muster

    [Fact]
    public async Task S169c_FR_HRM_WSP_27_RPT_08_each_tile_equals_the_list_behind_it_absenteeism_and_field_duty_days_equal_the_monthly_muster_for_all_and_for_a_one_department_scope()
    {
        var o = await ReportOrg.CreateAsync(_h);
        var second = await _h.PlaceAsync(o.Company, Ct);
        var shift = await o.ShiftAsync("09:00", "18:00");
        var (d1, d2, d3) = (o.Today.AddDays(-4), o.Today.AddDays(-3), o.Today.AddDays(-2));
        var (a1, _) = await o.HireAsync();
        var (a2, _) = await o.HireAsync();
        var (a3, _) = await o.HireAsync();
        var (b1, _) = await o.HireAsync(place: second);
        var (b2, _) = await o.HireAsync(place: second);
        var everyone = new[] { a1, a2, a3, b1, b2 };
        foreach (var e in everyone)
        {
            await o.RosterAsync(e, shift, d1, d2, d3);
        }

        (DateTimeOffset, string)[] OnTime(DateOnly d) => [(ReportOrg.At(d, "09:02"), "in"), (ReportOrg.At(d, "18:01"), "out")];
        (DateTimeOffset, string)[] Late(DateOnly d) => [(ReportOrg.At(d, "09:40"), "in"), (ReportOrg.At(d, "18:00"), "out")];

        // Department A: present, late, absent, a forgotten punch-out (incomplete) and a field-duty day; department B: present, late and absent days.
        await o.PunchAsync(a1, [.. OnTime(d1), .. OnTime(d2), .. Late(d3)]);
        await o.PunchAsync(a2, [.. Late(d1), .. OnTime(d3)]);
        await o.PunchAsync(a3, (ReportOrg.At(d1, "09:01"), "in"));
        await _h.RowAsync("hrm.duty_requests", o.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = a3, ["kind"] = "field_duty", ["status"] = "approved", ["company_id"] = o.Company,
            ["start_at"] = ReportOrg.At(d2, "00:00").ToUniversalTime(), ["end_at"] = ReportOrg.At(d3, "00:00").ToUniversalTime(),
        }, Ct);
        await o.PunchAsync(b1, [.. OnTime(d1), .. Late(d2)]);
        await o.PunchAsync(b2, [.. OnTime(d2), .. Late(d3)]);
        foreach (var e in everyone)
        {
            await o.ProcessAsync(e, d1, d3);
        }

        await FloorOfTwoAsync(_h, o.Company);
        var (from, to) = (o.Today.AddDays(-10), o.Today);

        // HR, scope all: the tiles and the muster of the same company and period.
        var rows = await MusterAsync(_h, o.Hr, o.Company, from, to);
        Assert.Equal(5, rows.Select(r => r.GetProperty("employmentId").GetGuid()).Distinct().Count());
        Assert.True(Sum(rows, "absentDays") > 0 && Sum(rows, "lateDays") > 0 && Sum(rows, "presentDays") > 0, "the muster has present, late and absent days");
        Assert.True(Sum(rows, "dutyDays") > 0, "the muster has a field-duty day");
        Assert.True(Sum(rows, "incompleteDays") > 0, "the muster has an incomplete day");
        AbsenteeismEqualsMuster(await TileAsync(_h, o.Hr, o.Company, "absenteeism", from, to), rows);
        var field = await TileAsync(_h, o.Hr, o.Company, "field_activity", from, to);
        Assert.Equal(Sum(rows, "dutyDays"), Value(field, "fieldDutyDays"));

        // An executive whose scope is department A, against the muster read by a reader with the same department scope on the muster's resource.
        var unitA = await _h.ScopeAsync("org_units", new { org_unit_ids = new[] { o.Place.OrgUnit } }, Ct);
        var executive = await _h.UserAsync(Ct);
        await _h.AssignAsync(executive, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read"], [("hrm.executive_dashboard", unitA)]), null, o.Today.AddDays(-1), null, Ct);
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.attendance_reports.read", "hrm.attendance_days.read"], [("hrm.attendance_days", unitA)]), null, o.Today.AddDays(-1), null, Ct);
        var unitRows = await MusterAsync(_h, reader, o.Company, from, to);
        Assert.Equal(new[] { a1, a2, a3 }.Order(), unitRows.Select(r => r.GetProperty("employmentId").GetGuid()).Distinct().Order());
        var unitTile = await TileAsync(_h, executive, o.Company, "absenteeism", from, to);
        AbsenteeismEqualsMuster(unitTile, unitRows);
        Assert.True(Value(unitTile, "workingDays") < Sum(rows, "presentDays") + Sum(rows, "lateDays") + Sum(rows, "halfDays") + Sum(rows, "absentDays") + Sum(rows, "leaveDays") + Sum(rows, "dutyDays") + Sum(rows, "incompleteDays"),
            "the department's figure is a part of the company's");
        Assert.Equal(Sum(unitRows, "dutyDays"), Value(await TileAsync(_h, executive, o.Company, "field_activity", from, to), "fieldDutyDays"));
    }

    // ------------------------------------------------------------------ leave utilisation against the leave balance summary

    [Fact]
    public async Task S169c_FR_HRM_WSP_27_RPT_08_each_tile_equals_the_list_behind_it_leave_utilisation_equals_the_leave_balance_summary_of_the_year()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var people = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            people.Add((await o.HireAsync()).Employment);
        }

        var type = await _h.PostAsync(o.Hr, "/api/hrm/leave-types", new
        {
            companyId = o.Company, code = "EXL" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(), nameI18n = new { en = "Executive list leave", ur = "رخصت" }, isPaid = true,
            counting = "working_days", unit = "day", requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, Ct);
        Assert.True(type.Status == HttpStatusCode.Created, type.Body);
        var typeId = type.Json.GetProperty("id").GetGuid();
        var policyFrom = new DateOnly(o.Today.Year - 1, 1, 1);
        var (leave, _) = await _h.ActivePolicyAsync(o.Hr, o.Company, "leave", new { types = new[] { new { leaveType = type.Json.GetProperty("code").GetString()!, entitlement = new { model = "manual" } } } }, policyFrom, Ct);
        var set = await _h.ActivateSetAsync(o.Hr, o.Company, "leave", policyFrom, Ct, (leave, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);

        // Leave added through the ledger's own endpoint (10 or 12.5 days each), and leave used: a usage entry of the ledger, as an approved request posts it, for two of them.
        foreach (var (employment, i) in people.Select((e, i) => (e, i)))
        {
            var grant = await _h.PostAsync(o.Hr, $"/api/hrm/employments/{employment}/leave-ledger", new { leaveTypeId = typeId, kind = "grant", quantity = i % 2 == 0 ? 10m : 12.5m, entryDate = Iso(o.Today), reason = "Granted for the test" }, Ct);
            Assert.True(grant.Status == HttpStatusCode.Created, grant.Body);
        }

        foreach (var (employment, quantity) in new[] { (people[0], -1.5m), (people[3], -2m) })
        {
            await _h.ExecAsync("""
                insert into hrm.leave_ledger (id, company_id, employment_id, leave_type_id, leave_year, entry_date, kind, quantity, reason, created_at, created_by)
                values ($1, $2, $3, $4, $5, $6, 'usage', $7, 'Taken in the test', $8, $9)
                """, Ct, Guid.CreateVersion7(), o.Company, employment, typeId, o.Today.Year, o.Today, quantity, _h.Clock.UtcNow, o.Hr);
        }

        // The tile is of the leave year of today (the calendar year), as the summary asked for that year.
        var summary = await OkAsync(_h, o.Hr, $"/api/hrm/leave/reports/balance_summary?companyId={o.Company}&leaveYear={o.Today.Year}&limit=500");
        Assert.False(summary.GetProperty("more").GetBoolean());
        var rows = Items(summary);
        Assert.True(SumDecimal(rows, "added") > 0 && SumDecimal(rows, "used") > 0, summary.GetRawText());
        var groups = summary.GetProperty("summary").GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(SumDecimal(rows, "added"), SumDecimal(groups, "added"));

        var tile = await TileAsync(_h, o.Hr, o.Company, "leave_utilisation", o.Today.AddDays(-30), o.Today);
        Assert.Equal(SumDecimal(rows, "added"), Value(tile, "added"));
        Assert.Equal(SumDecimal(rows, "used"), Value(tile, "used"));
        Assert.Equal(rows.Select(r => r.GetProperty("employmentId").GetGuid()).Distinct().LongCount(), tile.GetProperty("people").GetInt64());
    }

    // ------------------------------------------------------------------ the employee master and movements: active and inactive, department headcount, distribution

    [Fact]
    public async Task S169c_FR_HRM_WSP_27_RPT_08_each_tile_equals_the_list_behind_it_active_inactive_department_headcount_and_distribution_equal_the_employee_master_and_movements()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var second = await _h.PlaceAsync(o.Company, Ct);
        var inA = new List<Guid>();
        var inB = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            inA.Add((await o.HireAsync()).Employment);
        }

        for (var i = 0; i < 4; i++)
        {
            inB.Add((await o.HireAsync(place: second)).Employment);
        }

        // Grades (three and two people), two people on contract, one on notice in B, and one leaver in A twenty days ago (the movements' exit and no longer in the master).
        async Task<Guid> GradeAsync(string code) => (Guid)(await _h.RowAsync("hrm.grades", o.Company, new Dictionary<string, object?> { ["code"] = code }, Ct))["id"]!;
        var gradeX = await GradeAsync("GX" + Guid.NewGuid().ToString("N")[..6]);
        var gradeY = await GradeAsync("GY" + Guid.NewGuid().ToString("N")[..6]);
        foreach (var (employment, grade) in new[] { (inA[0], gradeX), (inA[1], gradeX), (inB[0], gradeX), (inA[2], gradeY), (inB[1], gradeY) })
        {
            await _h.ExecAsync("update hrm.employment_assignments set grade_id = $2 where employment_id = $1 and valid_to is null", Ct, employment, grade);
        }

        await _h.ExecAsync("update hrm.employments set employee_type = 'contract' where id = any($1)", Ct, new[] { inA[3], inB[2] });
        await _h.ExecAsync("update hrm.employments set status = 'on_notice' where id = $1", Ct, inB[3]);
        var left = o.Today.AddDays(-20);
        await _h.RowAsync("hrm.employment_events", o.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = inA[5], ["kind"] = "separation", ["status"] = "effective", ["effective_date"] = left, ["reason_code"] = "resignation",
        }, Ct);
        await _h.ExecAsync("update hrm.employments set separation_date = $1, status = 'separated' where id = $2", Ct, left, inA[5]);
        await FloorOfTwoAsync(_h, o.Company);
        var (from, to) = (o.Today.AddDays(-30), o.Today);

        var master = await OkAsync(_h, o.Hr, $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&limit=500");
        Assert.False(master.GetProperty("more").GetBoolean());
        var people = Items(master);
        Assert.Equal(9, people.Count);
        Assert.Equal(master.GetProperty("total").GetInt64(), people.Count);
        var movements = Items(await OkAsync(_h, o.Hr, $"/api/hrm/hr-reports/movements?companyId={o.Company}&from={Iso(from)}&to={Iso(to)}&limit=500"));
        var exits = movements.LongCount(m => m.GetProperty("movement").GetString() == "exit");
        Assert.Equal(1, exits);

        // Active and inactive: today's employees by status, and the exits of the period.
        var status = await TileAsync(_h, o.Hr, o.Company, "active_inactive", from, to);
        Assert.Equal(people.LongCount(p => p.GetProperty("status").GetString() == "active"), Value(status, "active"));
        Assert.Equal(people.LongCount(p => p.GetProperty("status").GetString() == "on_notice"), Value(status, "onNotice"));
        Assert.Equal(people.Count, Value(status, "active") + Value(status, "onNotice"));
        Assert.Equal(exits, Value(status, "left"));

        // Department headcount: the whole and each department of the tile's breakdown against the master grouped by unit.
        var departments = await TileAsync(_h, o.Hr, o.Company, "department_headcount", from, to);
        Assert.Equal(people.Count, Value(departments, "people"));
        Assert.Equal(people.Count, departments.GetProperty("people").GetInt64());
        var byUnit = people.GroupBy(p => p.GetProperty("orgUnitId").GetGuid().ToString()).ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal);
        var shown = departments.GetProperty("breakdown").GetProperty("groups").EnumerateArray().ToList();
        Assert.All(shown, g => Assert.False(g.GetProperty("suppressed").GetBoolean(), g.GetRawText()));
        Assert.Equal(byUnit.OrderBy(k => k.Key, StringComparer.Ordinal), shown.ToDictionary(g => g.GetProperty("key").GetString()!, g => g.GetProperty("people").GetInt64(), StringComparer.Ordinal).OrderBy(k => k.Key, StringComparer.Ordinal));
        Assert.Equal(JsonValueKind.Null, departments.GetProperty("breakdown").GetProperty("rest").ValueKind);

        // Distribution: the same people by grade and by employee type (categories of one whole company), against the master grouped here.
        var distribution = await TileAsync(_h, o.Hr, o.Company, "distribution", from, to);
        Assert.Equal(people.Count, Value(distribution, "people"));
        static Dictionary<string, long> Groups(IEnumerable<JsonElement> categories) =>
            categories.ToDictionary(g => g.GetProperty("key").GetString() ?? "(none)", g => g.GetProperty("people").GetInt64(), StringComparer.Ordinal);
        var categories = distribution.GetProperty("categories");
        Assert.All(categories.GetProperty("byGrade").EnumerateArray().Concat(categories.GetProperty("byEmployeeType").EnumerateArray()), g => Assert.False(g.GetProperty("suppressed").GetBoolean(), g.GetRawText()));
        var byGrade = people.GroupBy(p => p.GetProperty("gradeCode").GetString() ?? "(none)").ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal);
        Assert.Equal(byGrade.OrderBy(k => k.Key, StringComparer.Ordinal), Groups(categories.GetProperty("byGrade").EnumerateArray()).OrderBy(k => k.Key, StringComparer.Ordinal));
        var byType = people.GroupBy(p => p.GetProperty("employeeType").GetString()!).ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal);
        Assert.Equal(byType.OrderBy(k => k.Key, StringComparer.Ordinal), Groups(categories.GetProperty("byEmployeeType").EnumerateArray()).OrderBy(k => k.Key, StringComparer.Ordinal));
        Assert.Equal(3, byGrade.Count);
        Assert.Equal(2, byType.Count);
    }

    // ------------------------------------------------------------------ task completion against the assignment and completion report

    [Fact]
    public async Task S169c_FR_HRM_WSP_27_RPT_08_each_tile_equals_the_list_behind_it_task_completion_equals_the_assignment_and_completion_report()
    {
        var r = await TaskRig.CreateAsync(_h);
        var (third, _) = await r.Org.HireAsync("employee", r.Manager);
        var type = await r.TypeAsync();
        async Task<Guid> TaskAsync(Guid employment, string title, int dueInDays)
        {
            var draft = await r.DraftAsync(type, null, new { title, dueAt = _h.Clock.UtcNow.AddDays(dueInDays) });
            Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
            var id = draft.Json.GetProperty("id").GetGuid();
            var assigned = await r.AssignAsync(id, [employment]);
            Assert.True(assigned.Status == HttpStatusCode.OK, assigned.Body);
            return id;
        }

        // Completed (submitted and approved by the reviewer), open, open and overdue, and open.
        var done = await TaskAsync(r.Employee, "Completed", 3);
        await r.StartedAsync(r.EmployeeUser, done);
        Assert.Equal(HttpStatusCode.OK, (await r.ActAsync(r.EmployeeUser, done, "submit", new { summary = "Done" })).Status);
        var (review, _) = await r.ReviewTaskAsync(done);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.ManagerUser, $"/api/wf/tasks/{review}/approve", new { comment = "ok" }, Ct)).Status);
        await TaskAsync(r.Colleague, "Open", 9);
        var late = await TaskAsync(third, "Late", 1);
        await _h.ExecAsync("update hrm.tasks set due_at = $2 where id = $1", Ct, late, _h.Clock.UtcNow.AddDays(-3));
        await TaskAsync(third, "Also open", 5);
        await FloorOfTwoAsync(_h, r.Org.Company);
        var (from, to) = (r.Org.Today.AddDays(-7), r.Org.Today);

        var report = await OkAsync(_h, r.Org.Hr, $"/api/hrm/task-reports/assignment-completion?companyId={r.Org.Company}&from={Iso(from)}&to={Iso(to)}&groupBy=department&limit=500");
        var rows = Items(report);
        Assert.Equal(report.GetProperty("total").GetInt32(), rows.Count);
        Assert.Equal(4, Sum(rows, "assigned"));
        Assert.True(Sum(rows, "completed") > 0 && Sum(rows, "overdue") > 0 && Sum(rows, "pending") > 0, report.GetRawText());

        var tile = await TileAsync(_h, r.Org.Hr, r.Org.Company, "task_completion", from, to);
        Assert.Equal(Sum(rows, "assigned"), Value(tile, "assigned"));
        Assert.Equal(Sum(rows, "completed"), Value(tile, "completed"));
        Assert.Equal(Sum(rows, "pending"), Value(tile, "open"));
        Assert.Equal(Sum(rows, "overdue"), Value(tile, "overdue"));
        Assert.Equal(3, tile.GetProperty("people").GetInt64()); // three assignees
    }

    // ------------------------------------------------------------------ field activity: task events against the field activity by area report, duty days against the muster

    [Fact]
    public async Task S169c_FR_HRM_WSP_27_RPT_10_each_tile_equals_the_list_behind_it_field_activity_equals_the_task_events_by_area_and_the_musters_duty_days()
    {
        // A customer of its own: the phone add-on is switched on for it (the task events are captured on a phone), never on the customer the other tests share.
        var h = await AccessHarness.ForTenantAsync(fx, "texl");
        await LicenceGate.WaitAsync(Ct);
        try
        {
            if (Licensed.Add(h.Code))
            {
                await LocationRig.LicenseAsync(fx, h.Code);
            }
        }
        finally
        {
            LicenceGate.Release();
        }

        h.Clock.Reset();
        var geo = await LocationRig.CreateAsync(h);

        // Two task events of the employee today, one inside the site and one 400 m outside it.
        var type = TaskRig.Code("x");
        var made = await h.PostAsync(geo.Org.Hr, "/api/hrm/task-types", new { companyId = geo.Org.Company, code = type, name = new { en = "Gate check " + type }, locationPolicy = new { events = new[] { "start" }, outOfArea = "flag", requiresAssignedLocation = true } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        foreach (var (at, reason) in new[] { (LocationRig.Centre, (string?)null), (LocationRig.North(400m), "Customer asked me to come here") })
        {
            await StartedAtAsync(h, geo, type, at, reason);
        }

        // Two more people with processed attendance days, one of them a field-duty day.
        var shift = await geo.Org.ShiftAsync("09:00", "18:00");
        var day = geo.Org.Today.AddDays(-2);
        var (p1, _) = await geo.Org.HireAsync();
        var (p2, _) = await geo.Org.HireAsync();
        foreach (var e in new[] { p1, p2 })
        {
            await geo.Org.RosterAsync(e, shift, day, day.AddDays(1));
        }

        await geo.Org.PunchAsync(p1, (ReportOrg.At(day, "09:00"), "in"), (ReportOrg.At(day, "18:00"), "out"), (ReportOrg.At(day.AddDays(1), "09:00"), "in"), (ReportOrg.At(day.AddDays(1), "18:00"), "out"));
        await h.RowAsync("hrm.duty_requests", geo.Org.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = p2, ["kind"] = "field_duty", ["status"] = "approved", ["company_id"] = geo.Org.Company,
            ["start_at"] = ReportOrg.At(day, "00:00").ToUniversalTime(), ["end_at"] = ReportOrg.At(day.AddDays(1), "00:00").ToUniversalTime(),
        }, Ct);
        foreach (var e in new[] { p1, p2 })
        {
            await geo.Org.ProcessAsync(e, day, day.AddDays(1));
        }

        await FloorOfTwoAsync(h, geo.Org.Company);
        var (asked, today) = (geo.Org.Today.AddDays(-7), geo.Org.Today);

        // The figure covers the muster's whole months and says so (R-1409); the lists are asked for the very days the tile states.
        var tile = await TileAsync(h, geo.Org.Hr, geo.Org.Company, "field_activity", asked, today);
        var (from, to) = (DateOnly.Parse(tile.GetProperty("from").GetString()!, CultureInfo.InvariantCulture), DateOnly.Parse(tile.GetProperty("to").GetString()!, CultureInfo.InvariantCulture));
        Assert.Equal(new DateOnly(asked.Year, asked.Month, 1), from);
        Assert.Equal(new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(-1), to);
        var area = Items(await OkAsync(h, geo.Org.Hr, $"/api/hrm/task-reports/field-activity-area?companyId={geo.Org.Company}&from={Iso(from)}&to={Iso(to)}&groupBy=department&limit=500"));
        var rows = await MusterAsync(h, geo.Org.Hr, geo.Org.Company, from, to);
        Assert.True(Sum(rows, "dutyDays") > 0, "the muster has a field-duty day");

        Assert.Equal(Sum(rows, "dutyDays"), Value(tile, "fieldDutyDays"));
        Assert.Equal(Sum(area, "inside") + Sum(area, "outside") + Sum(area, "otherResults"), Value(tile, "taskEvents"));
        Assert.Equal(Sum(area, "inside"), Value(tile, "inside"));
        Assert.Equal(Sum(area, "outside"), Value(tile, "outside"));
        Assert.Equal(2m, Value(tile, "taskEvents")); // the two events captured today
    }

    /// <summary>A task of the rig's employee at the site, started from the phone with a position (the S1.67b map tests' way of making a task event).</summary>
    private static async Task StartedAtAsync(AccessHarness h, LocationRig geo, string type, (decimal Lat, decimal Lon) at, string? reason)
    {
        var draft = await h.PostAsync(geo.ManagerUser, TaskRig.Tasks, new { companyId = geo.Org.Company, typeCode = type, title = "Inspect the gate", dueAt = h.Clock.UtcNow.AddDays(1), assignedLocation = new { siteId = geo.Site } }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var task = draft.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(geo.ManagerUser, $"{TaskRig.Tasks}/{task}/assign", new { assignees = new[] { new { kind = "employee", id = geo.Employment } } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(geo.User, $"{TaskRig.Tasks}/{task}/acknowledge", new { }, Ct)).Status);
        using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(h.Code), geo.PhoneToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{TaskRig.Tasks}/{task}/start")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { location = new { status = "ok", latitude = at.Lat, longitude = at.Lon, accuracyM = 10m, mockLocation = false, reason } }, JsonSerializerOptions.Web), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", "exl-" + Guid.NewGuid().ToString("N"));
        request.Headers.Add("X-Device-Time", h.Clock.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        using var response = await client.SendAsync(request, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }
}
