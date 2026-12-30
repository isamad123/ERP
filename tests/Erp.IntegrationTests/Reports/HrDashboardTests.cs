#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Reports;

/// <summary>
/// The HR dashboard of slice S1.51b (FR-HRM-RPT-01, RPT-04, GHR-03, GHR-06) through the real API pipeline, the real access engine and a real PostgreSQL. Each tile is checked against the list its own
/// drill-down opens (a count equals the list), a manager's tiles cover the team only, a past day reproduces the headcount of that day, the age mix and the age filter are refused to a role that may not
/// read the date of birth, and no tile carries a pay or salary figure.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class HrDashboardTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Dashboard = "/api/hrm/hr-dashboard";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record Staff(ReportOrg Org, Guid Manager, Guid ManagerUser, Guid Team1, Guid Team2, Guid Outsider, (Guid OrgUnit, Guid Branch) Second, Guid SecondUnitPerson);

    /// <summary>A manager with two reports, a person outside the team and one more in a second unit: five people, all hired long ago.</summary>
    private async Task<Staff> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var second = await _h.PlaceAsync(o.Company, Ct);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        var (team1, _) = await o.HireAsync(manager: manager);
        var (team2, _) = await o.HireAsync(manager: manager);
        var (outsider, _) = await o.HireAsync();
        var (inSecond, _) = await o.HireAsync(place: second);
        return new Staff(o, manager, managerUser, team1, team2, outsider, second, inSecond);
    }

    private async Task<JsonElement> TilesAsync(Guid user, ReportOrg o, string query = "")
    {
        var answer = await _h.GetAsync(user, $"{Dashboard}?companyId={o.Company}{query}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json.Clone();
    }

    /// <summary>Opens a tile's drill-down as the same person and gives the total of the list behind it.</summary>
    private async Task<long> DrillTotalAsync(Guid user, JsonElement drill)
    {
        var code = drill.GetProperty("code").GetString()!;
        var query = string.Join("&", drill.GetProperty("query").EnumerateObject().Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value.ToString())}"));
        var path = code == "balance_summary" ? $"/api/hrm/leave/reports/{code}" : $"/api/hrm/hr-reports/{code}";
        var answer = await _h.GetAsync(user, $"{path}?{query}&limit=1", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json.GetProperty("total").GetInt64();
    }

    private Task<Guid> PersonOfAsync(Guid employment) => _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);

    [Fact]
    public async Task S151b_FR_HRM_RPT_01_the_headcount_tile_equals_the_employee_master_in_total_by_unit_and_by_grade_and_a_past_day_reproduces_its_headcount()
    {
        var s = await SetUpAsync();
        var today = s.Org.Today;
        var tiles = await TilesAsync(s.Org.Hr, s.Org);
        var headcount = tiles.GetProperty("tiles").GetProperty("headcount");
        Assert.Equal(5, headcount.GetProperty("total").GetInt64());
        Assert.Equal(5, await DrillTotalAsync(s.Org.Hr, headcount.GetProperty("drill")));

        var units = headcount.GetProperty("byUnit").GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(5, units.Sum(g => g.GetProperty("count").GetInt64()));
        Assert.All(units, g => Assert.False(string.IsNullOrEmpty(g.GetProperty("name").GetString())));
        foreach (var g in units)
        {
            Assert.Equal(g.GetProperty("count").GetInt64(), await DrillTotalAsync(s.Org.Hr, g.GetProperty("drill")));
        }

        var grades = headcount.GetProperty("byGrade").GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(5, grades.Sum(g => g.GetProperty("count").GetInt64()));
        foreach (var g in grades.Where(g => g.GetProperty("drill").ValueKind == JsonValueKind.Object))
        {
            Assert.Equal(g.GetProperty("count").GetInt64(), await DrillTotalAsync(s.Org.Hr, g.GetProperty("drill")));
        }

        // A leaver 30 days ago and a joiner 10 days ago: today's headcount follows them, and an earlier day reproduces what it was then.
        await _h.ExecAsync("update hrm.employments set separation_date = $1, status = 'separated' where id = $2", Ct, today.AddDays(-30), s.Outsider);
        await _h.ExecAsync("update hrm.employments set joining_date = $1, service_start_date = $1 where id = $2", Ct, today.AddDays(-10), s.SecondUnitPerson);
        Assert.Equal(4, (await TilesAsync(s.Org.Hr, s.Org)).GetProperty("tiles").GetProperty("headcount").GetProperty("total").GetInt64());
        var before = (await TilesAsync(s.Org.Hr, s.Org, $"&asOf={Iso(today.AddDays(-40))}")).GetProperty("tiles").GetProperty("headcount");
        Assert.Equal(4, before.GetProperty("total").GetInt64());
        Assert.Equal(0, (await TilesAsync(s.Org.Hr, s.Org, $"&asOf={Iso(today.AddDays(-100))}")).GetProperty("tiles").GetProperty("headcount").GetProperty("total").GetInt64());
    }

    [Fact]
    public async Task S151b_FR_HRM_RPT_01_FR_HRM_RPT_04_a_manager_sees_only_the_team_in_every_tile_and_an_employee_may_not_open_the_dashboard()
    {
        var s = await SetUpAsync();
        var tiles = (await TilesAsync(s.ManagerUser, s.Org)).GetProperty("tiles");
        var headcount = tiles.GetProperty("headcount");
        Assert.Equal(2, headcount.GetProperty("total").GetInt64()); // the team, not the manager's own record and not the company
        Assert.Equal(2, await DrillTotalAsync(s.ManagerUser, headcount.GetProperty("drill")));
        Assert.Equal(2, tiles.GetProperty("demographics").GetProperty("total").GetInt64());
        Assert.Equal(2, tiles.GetProperty("attrition").GetProperty("closing").GetInt64());

        var employeeUser = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employeeUser, $"{Dashboard}?companyId={s.Org.Company}", Ct)).Status);

        var other = await _h.CompanyAsync(Ct);
        var viewer = await _h.UserAsync(Ct);
        await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read", "hrm.employment_events.read"], [("*", "all")]), other, s.Org.Today.AddDays(-1), null, Ct);
        var foreign = (await TilesAsync(viewer, s.Org)).GetProperty("tiles");
        Assert.Equal(0, foreign.GetProperty("headcount").GetProperty("total").GetInt64());
        Assert.Equal(0, foreign.GetProperty("movements").GetProperty("joiners").GetInt64());
        Assert.Equal(0, foreign.GetProperty("expiries").GetProperty("total").GetInt64());
    }

    [Fact]
    public async Task S151b_FR_HRM_RPT_01_the_joiners_and_leavers_tile_equals_the_movements_of_each_month_and_attrition_shows_its_formula()
    {
        var s = await SetUpAsync();
        var today = s.Org.Today;
        var left = today.AddDays(-20);
        await _h.RowAsync("hrm.employment_events", s.Org.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = s.Outsider, ["kind"] = "separation", ["status"] = "effective", ["effective_date"] = left, ["reason_code"] = "resignation",
        }, Ct);
        await _h.ExecAsync("update hrm.employments set separation_date = $1, status = 'separated' where id = $2", Ct, left, s.Outsider);

        var tiles = (await TilesAsync(s.Org.Hr, s.Org)).GetProperty("tiles");
        var movements = tiles.GetProperty("movements");
        var months = movements.GetProperty("months").EnumerateArray().ToList();
        Assert.Equal(12, months.Count);
        Assert.Equal(5, movements.GetProperty("joiners").GetInt64());
        Assert.Equal(1, movements.GetProperty("exits").GetInt64());
        foreach (var m in months)
        {
            Assert.Equal(m.GetProperty("joiners").GetInt64(), await DrillTotalAsync(s.Org.Hr, m.GetProperty("joinersDrill")));
            Assert.Equal(m.GetProperty("exits").GetInt64(), await DrillTotalAsync(s.Org.Hr, m.GetProperty("exitsDrill")));
        }

        var attrition = tiles.GetProperty("attrition");
        Assert.Equal(1, attrition.GetProperty("leavers").GetInt64());
        Assert.Equal(1, await DrillTotalAsync(s.Org.Hr, attrition.GetProperty("leaversDrill")));
        var opening = attrition.GetProperty("opening").GetInt64();
        var closing = attrition.GetProperty("closing").GetInt64();
        Assert.Equal(opening, await DrillTotalAsync(s.Org.Hr, attrition.GetProperty("openingDrill")));
        Assert.Equal(closing, await DrillTotalAsync(s.Org.Hr, attrition.GetProperty("closingDrill")));
        Assert.Equal(4, closing);
        Assert.Equal("leavers / ((opening + closing) / 2)", attrition.GetProperty("formula").GetString());
        var average = (opening + closing) / 2m;
        Assert.Equal(average.ToString("0.0", CultureInfo.InvariantCulture), attrition.GetProperty("average").GetString());
        Assert.Equal(Math.Round(100m / average, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture), attrition.GetProperty("ratePercent").GetString());

        // A window that holds nobody has no average: the rate is not a number, never zero by default.
        var early = (await TilesAsync(s.Org.Hr, s.Org, $"&from={Iso(today.AddDays(-400))}&to={Iso(today.AddDays(-380))}")).GetProperty("tiles").GetProperty("attrition");
        Assert.Equal(JsonValueKind.Null, early.GetProperty("ratePercent").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(s.Org.Hr, $"{Dashboard}?companyId={s.Org.Company}&from=2026-02-01&to=2026-01-01", Ct)).Status);
    }

    [Fact]
    public async Task S151b_FR_HRM_RPT_01_FR_HRM_GHR_06_gender_and_age_bands_equal_their_lists_and_a_role_without_the_date_of_birth_gets_no_age_mix_and_no_age_filter()
    {
        var s = await SetUpAsync();
        var today = s.Org.Today;
        var people = new[] { s.Manager, s.Team1, s.Team2, s.Outsider, s.SecondUnitPerson };
        var ages = new int?[] { 22, 30, 41, 58, null };
        for (var i = 0; i < people.Length; i++)
        {
            await _h.ExecAsync("update hrm.persons set gender = $1, date_of_birth = $2 where id = $3", Ct, i < 2 ? "female" : "male", ages[i] is { } a ? today.AddYears(-a).AddDays(-3) : null, await PersonOfAsync(people[i]));
        }

        var demo = (await TilesAsync(s.Org.Hr, s.Org)).GetProperty("tiles").GetProperty("demographics");
        var gender = demo.GetProperty("gender");
        Assert.Equal(2, gender.GetProperty("female").GetInt64());
        Assert.Equal(3, gender.GetProperty("male").GetInt64());
        Assert.Equal(2, await DrillTotalAsync(s.Org.Hr, gender.GetProperty("femaleDrill")));
        Assert.Equal(3, await DrillTotalAsync(s.Org.Hr, gender.GetProperty("maleDrill")));

        Assert.True(demo.GetProperty("ageAvailable").GetBoolean());
        var bands = demo.GetProperty("ageBands").EnumerateArray().ToList();
        Assert.Equal(new long[] { 1, 1, 1, 0, 1 }, bands.Select(b => b.GetProperty("count").GetInt64())); // 22, 30, 41, none in 45 to 54, 58
        Assert.Equal(1, demo.GetProperty("unknownAge").GetInt64());
        foreach (var b in bands)
        {
            Assert.Equal(b.GetProperty("count").GetInt64(), await DrillTotalAsync(s.Org.Hr, b.GetProperty("drill")));
        }

        // A role that may not read the date of birth: the gender mix stays, the age mix is "not available" and the age filter is refused (never a partial count).
        var blind = await _h.UserAsync(Ct);
        await _h.AssignAsync(blind, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read", "hrm.employment_events.read"], [("*", "all")], [("hrm.persons", "class:personal", "hidden")]), null, today.AddDays(-1), null, Ct);
        var restricted = (await TilesAsync(blind, s.Org)).GetProperty("tiles").GetProperty("demographics");
        Assert.False(restricted.GetProperty("ageAvailable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, restricted.GetProperty("ageBands").ValueKind);
        Assert.Equal(5, restricted.GetProperty("total").GetInt64());
        var refused = await _h.GetAsync(blind, $"/api/hrm/hr-reports/employee_master?companyId={s.Org.Company}&ageFrom=20", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains("errors.hrm.report.age_not_permitted", refused.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(s.Org.Hr, $"/api/hrm/hr-reports/employee_master?companyId={s.Org.Company}&ageFrom=50&ageTo=20", Ct)).Status);
    }

    [Fact]
    public async Task S151b_FR_HRM_RPT_01_contract_and_probation_expiries_equal_the_expiries_report_inside_the_window_and_a_manager_gets_only_the_team()
    {
        var s = await SetUpAsync();
        var today = s.Org.Today;
        await _h.ExecAsync("update hrm.employments set expected_end_date = $1 where id = $2", Ct, today.AddDays(12), s.Team1);
        await _h.ExecAsync("update hrm.employments set expected_end_date = $1 where id = $2", Ct, today.AddDays(40), s.Outsider);
        await _h.ExecAsync("update hrm.employments set expected_end_date = $1 where id = $2", Ct, today.AddDays(300), s.Team2);
        await _h.RowAsync("hrm.probation_records", s.Org.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = s.Team2, ["start_date"] = today.AddDays(-80), ["end_date"] = today.AddDays(5), ["status"] = "in_progress",
        }, Ct);
        await _h.RowAsync("hrm.probation_records", s.Org.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = s.SecondUnitPerson, ["start_date"] = today.AddDays(-80), ["end_date"] = today.AddDays(-20), ["extended_to"] = today.AddDays(25), ["status"] = "extended",
        }, Ct);

        var expiries = (await TilesAsync(s.Org.Hr, s.Org)).GetProperty("tiles").GetProperty("expiries"); // the default window is 60 days
        Assert.Equal(60, expiries.GetProperty("days").GetInt32());
        Assert.Equal(2, expiries.GetProperty("contractEnd").GetInt64());
        Assert.Equal(2, expiries.GetProperty("probationEnd").GetInt64()); // the second one counts its extended last day, not the first
        Assert.Equal(4, expiries.GetProperty("total").GetInt64());
        Assert.Equal(4, await DrillTotalAsync(s.Org.Hr, expiries.GetProperty("drill")));
        Assert.Equal(2, await DrillTotalAsync(s.Org.Hr, expiries.GetProperty("contractDrill")));
        Assert.Equal(2, await DrillTotalAsync(s.Org.Hr, expiries.GetProperty("probationDrill")));
        var next = expiries.GetProperty("next").EnumerateArray().ToList();
        Assert.Equal(new[] { 5, 12, 25, 40 }, next.Select(n => n.GetProperty("daysToEnd").GetInt32()));
        Assert.All(next, n => Assert.False(string.IsNullOrEmpty(n.GetProperty("unitName").GetString())));

        var short30 = (await TilesAsync(s.Org.Hr, s.Org, "&days=30")).GetProperty("tiles").GetProperty("expiries");
        Assert.Equal(3, short30.GetProperty("total").GetInt64());
        Assert.Equal(3, await DrillTotalAsync(s.Org.Hr, short30.GetProperty("drill")));

        var team = (await TilesAsync(s.ManagerUser, s.Org)).GetProperty("tiles").GetProperty("expiries"); // the team is Team1 (contract) and Team2 (probation)
        Assert.Equal(2, team.GetProperty("total").GetInt64());
        Assert.Equal(2, await DrillTotalAsync(s.ManagerUser, team.GetProperty("drill")));
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(s.Org.Hr, $"{Dashboard}?companyId={s.Org.Company}&days=900", Ct)).Status);
    }

    [Fact]
    public async Task S151b_FR_HRM_RPT_01_FR_HRM_GHR_06_leave_liability_needs_the_leave_report_permission_and_shows_units_with_a_drill_to_the_valuation_R_571()
    {
        var s = await SetUpAsync();
        var reportsOnly = await _h.UserAsync(Ct);
        await _h.AssignAsync(reportsOnly, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read", "hrm.employment_events.read"], [("*", "all")]), null, s.Org.Today.AddDays(-1), null, Ct);
        var without = (await TilesAsync(reportsOnly, s.Org)).GetProperty("tiles").GetProperty("leaveLiability");
        Assert.False(without.GetProperty("available").GetBoolean());
        Assert.Equal("permission", without.GetProperty("reason").GetString());

        var withLeave = await _h.UserAsync(Ct);
        await _h.AssignAsync(withLeave, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read", "hrm.leave_reports.read", "hrm.leave_ledger.read"], [("*", "all")]), null, s.Org.Today.AddDays(-1), null, Ct);
        var tile = (await TilesAsync(withLeave, s.Org)).GetProperty("tiles").GetProperty("leaveLiability");
        Assert.True(tile.GetProperty("available").GetBoolean());
        Assert.Equal(s.Org.Today.Year, tile.GetProperty("leaveYear").GetInt32());
        Assert.False(tile.TryGetProperty("valuation", out _)); // R-571: the dashboard never values everyone in scope; the value is worked out on request (R-199, R-502) at the drill below
        Assert.Equal("leave_liability", tile.GetProperty("valuationDrill").GetProperty("code").GetString());
        Assert.Equal(tile.GetProperty("byType").GetArrayLength() == 0 ? 0 : tile.GetProperty("byType").EnumerateArray().Sum(t => t.GetProperty("people").GetInt64()),
            (await _h.GetAsync(withLeave, $"/api/hrm/leave/reports/balance_summary?companyId={s.Org.Company}&leaveYear={s.Org.Today.Year}", Ct)).Json.GetProperty("summary").GetProperty("groups").EnumerateArray().Sum(g => g.GetProperty("people").GetInt64()));
    }

    [Fact]
    public async Task G33_FR_HRM_RPT_01_the_leave_tile_counts_every_kind_in_its_own_unit_half_days_too()
    {
        var s = await SetUpAsync();
        foreach (var (code, unit, quantity) in new[] { ("A-DAY", "day", 12.5m), ("B-HALF", "half_day", 7m), ("C-HOUR", "hour", 40m) })
        {
            var type = (Guid)(await _h.RowAsync("hrm.leave_types", s.Org.Company, new Dictionary<string, object?> { ["code"] = code, ["unit"] = unit, ["counting"] = unit == "hour" ? "hours" : "working_days" }, Ct))["id"]!;
            await _h.RowAsync("hrm.leave_ledger", s.Org.Company, new Dictionary<string, object?>
            {
                ["employment_id"] = s.Team1, ["leave_type_id"] = type, ["leave_year"] = s.Org.Today.Year, ["entry_date"] = s.Org.Today, ["kind"] = "grant", ["quantity"] = quantity,
            }, Ct);
        }

        var tile = (await TilesAsync(s.Org.Hr, s.Org)).GetProperty("tiles").GetProperty("leaveLiability");
        Assert.Equal(["day", "half_day", "hour"], tile.GetProperty("byType").EnumerateArray().Select(t => t.GetProperty("unit").GetString()).Order(StringComparer.Ordinal));
        WebAnswers.Same("hr-dashboard-leave", tile, "unit");
    }

    [Fact]
    public async Task S151b_FR_HRM_RPT_04_FR_HRM_GHR_06_the_catalogue_lists_the_tiles_by_permission_and_no_tile_carries_a_pay_or_salary_figure()
    {
        var s = await SetUpAsync();
        var catalogue = (await _h.GetAsync(s.Org.Hr, "/api/hrm/report-catalogue", Ct)).Json.GetProperty("entries").EnumerateArray().ToList();
        var tiles = catalogue.Where(e => e.GetProperty("kind").GetString() == "tile").Select(e => e.GetProperty("code").GetString()!).Order(StringComparer.Ordinal).ToList();
        Assert.Contains("hr.tile.headcount", tiles);
        Assert.Contains("hr.tile.expiries", tiles);
        Assert.Contains(catalogue, e => e.GetProperty("code").GetString() == "hr.expiries" && e.GetProperty("kind").GetString() == "report");

        var reportsOnly = await _h.UserAsync(Ct);
        await _h.AssignAsync(reportsOnly, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read"], [("*", "all")]), null, s.Org.Today.AddDays(-1), null, Ct);
        var narrow = (await _h.GetAsync(reportsOnly, "/api/hrm/report-catalogue", Ct)).Json.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("code").GetString()).ToList();
        Assert.DoesNotContain("hr.tile.leave_liability", narrow); // its permission is the leave report permission

        // R-571: no tile carries a money figure; the leave value is asked for at the leave liability endpoint (its own tests: Leave/LeaveLiabilityTests, salary class and access log).
        var body = (await _h.GetAsync(s.Org.Hr, $"{Dashboard}?companyId={s.Org.Company}", Ct)).Body;
        Assert.DoesNotMatch("(?i)\"[a-z]*(salary|wage|amount|ctc|bonus|allowance|compensation|iban|tax)[a-z]*\"\\s*:", body);
    }
}
