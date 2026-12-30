#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Reports;

/// <summary>
/// The executive workspace of slice S1.69c (FR-HRM-WSP-27 to -33, RPT-08, RPT-10; R-1390 to R-1398) through the real API, the real access engine and a real PostgreSQL: aggregated figures over the
/// executive scope, the small-group floor with its second suppression, drill-downs that answer "not found" outside the scope, the individual level only with the report's permission, the
/// compensation tile only with the salary class over everyone in view (and logged), the map behind its three switches, and definitions that come from the one entry the figure is evaluated from.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ExecutiveDashboardTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Exec = "/api/hrm/executive";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// A company with three departments: A (6 people at location L1, region TA), B (2 people at L2, region TB) and C (5 people at L2); an executive with the baseline role (scope all, no salary
    /// class, no map) and a tenant administrator who changes settings.
    /// </summary>
    private sealed record Rig(ReportOrg Org, Guid UnitA, Guid UnitB, Guid UnitC, Guid L1, Guid L2, List<Guid> People, Guid Executive, Guid Admin);

    private async Task<Rig> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var b = await _h.PlaceAsync(o.Company, Ct);
        var c = await _h.PlaceAsync(o.Company, Ct);
        async Task<Guid> LocationAsync(Guid branch, string region)
        {
            var id = (Guid)(await _h.RowAsync("org.locations", o.Company, new Dictionary<string, object?> { ["branch_id"] = branch }, Ct))["id"]!;
            await _h.ExecAsync("update org.locations set region_code = $2, row_version = row_version + 1 where id = $1", Ct, id, region);
            return id;
        }

        var l1 = await LocationAsync(o.Place.Branch, "TA");
        var l2 = await LocationAsync(b.Branch, "TB");
        var people = new List<Guid>();
        foreach (var (place, location, count) in new[] { (o.Place, l1, 6), (b, l2, 2), (c, l2, 5) })
        {
            for (var i = 0; i < count; i++)
            {
                var (employment, _) = await o.HireAsync(place: place);
                await _h.ExecAsync("update hrm.employment_assignments set location_id = $2 where employment_id = $1", Ct, employment, location);
                people.Add(employment);
            }
        }

        return new Rig(o, o.Place.OrgUnit, b.OrgUnit, c.OrgUnit, l1, l2, people, await _h.UserAsync(Ct, null, "executive"), await _h.UserAsync(Ct, null, "tenant_admin"));
    }

    /// <summary>Sets a company setting; the executive privacy settings are held for a second administrator (review L3, R-1402), who approves here.</summary>
    private async Task SetAsync(Rig r, string key, object value)
    {
        var set = await _h.PutAsync(r.Admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = r.Org.Company, value, reason = "test" }, Ct);
        Assert.True(set.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, set.Body);
        if (key is "hrm.exec.min_group_size" or "hrm.att.map_executive_level")
        {
            Assert.Equal(HttpStatusCode.Accepted, set.Status); // never in force on one person's say
            var approved = await _h.PostAsync(await _h.UserAsync(Ct, null, "tenant_admin"), $"/api/iam/maker-checker-requests/{set.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "test" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }
    }

    private async Task<JsonElement> OkAsync(Guid user, string path)
    {
        var answer = await _h.GetAsync(user, path, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, path + " " + answer.Body);
        return answer.Json;
    }

    private static JsonElement Tile(JsonElement dashboard, string code) =>
        dashboard.GetProperty("tiles").EnumerateArray().Single(t => t.GetProperty("code").GetString() == code);

    private static JsonElement Group(JsonElement groups, Guid key) => groups.EnumerateArray().Single(g => g.GetProperty("key").GetString() == key.ToString());

    [Fact]
    public async Task S169c_FR_HRM_WSP_27_WSP_28_an_executive_sees_aggregated_figures_of_the_scope_with_small_groups_hidden_and_no_person_named()
    {
        var r = await SetUpAsync();
        var answer = await _h.GetAsync(r.Executive, $"{Exec}/dashboard?companyId={r.Org.Company}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var d = answer.Json;

        var headcount = Tile(d, "headcount");
        Assert.Equal(13, headcount.GetProperty("people").GetInt64());
        Assert.Equal("13", headcount.GetProperty("values").GetProperty("people").GetString());
        Assert.Equal(5, d.GetProperty("floor").GetInt32()); // not set: the suggested floor of 5 (finding 5)
        Assert.True(headcount.GetProperty("cacheable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, headcount.GetProperty("individual").ValueKind); // the executive holds no report permission: no individual level
        Assert.DoesNotContain("individual", headcount.GetProperty("levels").EnumerateArray().Select(l => l.GetString()));

        // Departments: A (6) shown; B (2) under the floor; C (5) hidden with it, or the total less A and C would give B away.
        var departments = Tile(d, "department_headcount").GetProperty("breakdown").GetProperty("groups");
        Assert.Equal(6, Group(departments, r.UnitA).GetProperty("people").GetInt64());
        Assert.True(Group(departments, r.UnitB).GetProperty("suppressed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Group(departments, r.UnitB).GetProperty("people").ValueKind);
        Assert.True(Group(departments, r.UnitC).GetProperty("suppressed").GetBoolean());

        // Attendance today is the attendance dashboard's own classification of the same people.
        var attendance = (await OkAsync(r.Org.Hr, $"/api/hrm/attendance/dashboard?companyId={r.Org.Company}")).GetProperty("totals");
        var today = Tile(d, "attendance_today");
        Assert.Equal(attendance.GetProperty("headcount").GetInt64(), today.GetProperty("people").GetInt64());
        Assert.Equal(attendance.GetProperty("scheduled").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture), today.GetProperty("values").GetProperty("scheduled").GetString());

        // The headcount equals the list behind it for someone who may read the list (HR, scope all).
        var master = await OkAsync(r.Org.Hr, $"/api/hrm/hr-reports/employee_master?companyId={r.Org.Company}&limit=1");
        Assert.Equal(master.GetProperty("total").GetInt64(), Tile(await OkAsync(r.Org.Hr, $"{Exec}/dashboard?companyId={r.Org.Company}"), "headcount").GetProperty("people").GetInt64());

        // No compensation without the salary class (absent, not zero), no map without its permission, and no person named anywhere.
        Assert.DoesNotContain(d.GetProperty("tiles").EnumerateArray(), t => t.GetProperty("code").GetString() == "compensation");
        Assert.False(d.GetProperty("map").GetProperty("offered").GetBoolean());
        foreach (var leak in new[] { "employeeNo", "firstName", "lastName", "employmentId" })
        {
            Assert.DoesNotContain(leak, answer.Body, StringComparison.Ordinal);
        }

        // The page is closed to people without the executive workspace.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, null, "employee"), $"{Exec}/dashboard", Ct)).Status);
    }

    [Fact]
    public async Task S169c_FR_HRM_WSP_28_review_H1_a_hidden_department_cannot_be_asked_for_alone_or_subtracted_through_another_answer()
    {
        // Floor 5: A 6 at L1, B 2 at L2, C 5 at L2. B is under the floor; C would give B away (total less A less C), so B and C are only ever shown together.
        var r = await SetUpAsync();
        var company = $"companyId={r.Org.Company}";

        // Asked for alone, B, C and the location L2 show no number on any tile.
        foreach (var place in new[] { $"unitId={r.UnitB}", $"unitId={r.UnitC}", $"locationId={r.L2}", "region=TB" })
        {
            foreach (var tile in (await OkAsync(r.Executive, $"{Exec}/dashboard?{company}&{place}&codes=headcount,attendance_today,active_inactive")).GetProperty("tiles").EnumerateArray())
            {
                Assert.True(tile.GetProperty("suppressed").GetBoolean(), place + " " + tile.GetRawText());
                Assert.Equal(JsonValueKind.Null, tile.GetProperty("values").ValueKind);
            }

            var drill = await OkAsync(r.Executive, $"{Exec}/indicators/attendance_today?{company}&{place}&level=department");
            Assert.True(drill.GetProperty("suppressed").GetBoolean());
            Assert.Equal(0, drill.GetProperty("groups").GetArrayLength());
        }

        // Every level gives B and C only as one rest of 7: the whole less what is listed is that rest, for the count and for every value.
        var whole = Tile(await OkAsync(r.Executive, $"{Exec}/dashboard?{company}&codes=attendance_today"), "attendance_today");
        foreach (var level in new[] { "department", "location", "region" })
        {
            var answer = await OkAsync(r.Executive, $"{Exec}/indicators/attendance_today?{company}&level={level}");
            var listed = answer.GetProperty("groups").EnumerateArray().Where(g => !g.GetProperty("suppressed").GetBoolean()).ToList();
            Assert.Equal(6, Assert.Single(listed).GetProperty("people").GetInt64());
            var rest = answer.GetProperty("rest");
            Assert.Equal(7, rest.GetProperty("people").GetInt64());
            foreach (var value in whole.GetProperty("values").EnumerateObject())
            {
                Assert.Equal(decimal.Parse(value.Value.GetString()!, System.Globalization.CultureInfo.InvariantCulture),
                    decimal.Parse(listed[0].GetProperty("values").GetProperty(value.Name).GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                    + decimal.Parse(rest.GetProperty("values").GetProperty(value.Name).GetString()!, System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        // A inside its own place is shown (6 people): only kept groups make up a place's figure.
        Assert.Equal(6, Tile(await OkAsync(r.Executive, $"{Exec}/dashboard?{company}&unitId={r.UnitA}&codes=headcount"), "headcount").GetProperty("people").GetInt64());
        Assert.Equal(6, Tile(await OkAsync(r.Executive, $"{Exec}/dashboard?{company}&locationId={r.L1}&codes=headcount"), "headcount").GetProperty("people").GetInt64());

        // Lowering the floor to 2 (every cell reaches it) shows B and C on their own again.
        await SetAsync(r, "hrm.exec.min_group_size", 2);
        Assert.Equal(2, Tile(await OkAsync(r.Executive, $"{Exec}/dashboard?{company}&unitId={r.UnitB}&codes=headcount"), "headcount").GetProperty("people").GetInt64());
    }

    [Fact]
    public void S169c_FR_HRM_WSP_30_review_M1_the_executive_map_hides_the_counts_of_a_site_under_the_floor()
    {
        var one = Guid.CreateVersion7();
        var big = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        var summary = new
        {
            companyId = Guid.CreateVersion7(),
            date = "2026-12-16",
            sites = new[] { new { id = one, name = new { en = "Client site" } } },
            bySite = new[]
            {
                new { siteId = one, punches = 2, people = 1, inside = 0, outside = 2, exceptions = 1, sentLater = 0 },
                new { siteId = big, punches = 40, people = 20, inside = 38, outside = 2, exceptions = 0, sentLater = 1 },
                new { siteId = other, punches = 16, people = 8, inside = 16, outside = 0, exceptions = 0, sentLater = 0 },
            },
        };
        var shown = JsonSerializer.SerializeToElement(Erp.Hrm.Infrastructure.Reports.Executive.ExecutiveIndicatorService.FloorSites(summary, 5), WebJson);
        var bySite = shown.GetProperty("bySite").EnumerateArray().ToDictionary(e => e.GetProperty("siteId").GetGuid());

        // The one-person site shows no counts; the next smallest is hidden with it, so neither can be worked out from a total.
        Assert.True(bySite[one].GetProperty("suppressed").GetBoolean());
        Assert.False(bySite[one].TryGetProperty("outside", out _));
        Assert.False(bySite[one].TryGetProperty("exceptions", out _));
        Assert.True(bySite[other].GetProperty("suppressed").GetBoolean());
        Assert.Equal(20, bySite[big].GetProperty("people").GetInt32());
        Assert.Equal("Client site", shown.GetProperty("sites")[0].GetProperty("name").GetProperty("en").GetString()); // the organization's sites stay listed
    }

    [Fact]
    public async Task S169c_FR_HRM_WSP_28_WSP_29_drill_downs_reach_departments_locations_and_regions_of_the_scope_and_anything_outside_is_not_found()
    {
        var r = await SetUpAsync();
        await SetAsync(r, "hrm.exec.min_group_size", 2);

        var regions = await OkAsync(r.Executive, $"{Exec}/indicators/headcount?companyId={r.Org.Company}&level=region");
        Assert.False(regions.GetProperty("cacheable").GetBoolean()); // a drill-down needs a connection (WSP-32)
        var byRegion = regions.GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("key").GetString()!, g => g.GetProperty("people").GetInt64());
        Assert.Equal(6, byRegion["TA"]);
        Assert.Equal(7, byRegion["TB"]);

        var locations = (await OkAsync(r.Executive, $"{Exec}/indicators/headcount?companyId={r.Org.Company}&level=location")).GetProperty("groups");
        Assert.Equal(7, Group(locations, r.L2).GetProperty("people").GetInt64());

        // Inside a region, by department: B (2) is shown now that the floor is 2.
        var insideTb = (await OkAsync(r.Executive, $"{Exec}/indicators/headcount?companyId={r.Org.Company}&level=department&region=TB")).GetProperty("groups");
        Assert.Equal(2, Group(insideTb, r.UnitB).GetProperty("people").GetInt64());
        Assert.Equal(5, Group(insideTb, r.UnitC).GetProperty("people").GetInt64());
        Assert.DoesNotContain(insideTb.EnumerateArray(), g => g.GetProperty("key").GetString() == r.UnitA.ToString());

        // A regional manager: the executive workspace with a scope of departments B and C only (no new scope kind, finding 6).
        var regional = await _h.UserAsync(Ct);
        var scope = await _h.ScopeAsync("org_units", new { org_unit_ids = new[] { r.UnitB, r.UnitC } }, Ct);
        await _h.AssignAsync(regional, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read"], [("hrm.executive_dashboard", scope)]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(7, Tile(await OkAsync(regional, $"{Exec}/dashboard?companyId={r.Org.Company}"), "headcount").GetProperty("people").GetInt64());
        var compared = (await OkAsync(regional, $"{Exec}/indicators/headcount?companyId={r.Org.Company}&level=department")).GetProperty("groups");
        Assert.Equal(2, compared.GetArrayLength()); // a comparison only among the departments inside the scope

        // Outside the scope is "not found", never an empty answer: a department, a region, a location, a company.
        foreach (var path in new[]
        {
            $"{Exec}/indicators/headcount?companyId={r.Org.Company}&level=location&unitId={r.UnitA}",
            $"{Exec}/indicators/headcount?companyId={r.Org.Company}&level=department&region=TA",
            $"{Exec}/indicators/headcount?companyId={r.Org.Company}&level=department&locationId={r.L1}",
            $"{Exec}/dashboard?companyId={Guid.CreateVersion7()}",
        })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(regional, path, Ct)).Status);
        }

        // A level the indicator does not offer, an unknown indicator, and the individuals without the report's permission: not found.
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Executive, $"{Exec}/indicators/workforce_trend?companyId={r.Org.Company}&level=department", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Executive, $"{Exec}/indicators/made_up?level=department", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Executive, $"{Exec}/indicators/headcount?companyId={r.Org.Company}&level=individual", Ct)).Status);

        // HR holds the employee report: the individual level is the report itself, with the filters of the place asked.
        var individual = await OkAsync(r.Org.Hr, $"{Exec}/indicators/headcount?companyId={r.Org.Company}&level=individual&unitId={r.UnitA}");
        Assert.Equal("hr.employee_master", individual.GetProperty("drill").GetProperty("report").GetString());
        Assert.Equal(r.UnitA.ToString(), individual.GetProperty("drill").GetProperty("query").GetProperty("unitId").GetString());
    }

    [Fact]
    public async Task S169c_FR_HRM_WSP_28_the_floor_hides_a_whole_figure_of_a_small_scope_until_the_customer_lowers_it()
    {
        var r = await SetUpAsync();
        var small = await _h.UserAsync(Ct);
        var scope = await _h.ScopeAsync("org_units", new { org_unit_ids = new[] { r.UnitB } }, Ct);
        await _h.AssignAsync(small, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read"], [("hrm.executive_dashboard", scope)]), null, _h.Today.AddDays(-1), null, Ct);

        var hidden = Tile(await OkAsync(small, $"{Exec}/dashboard?companyId={r.Org.Company}"), "headcount");
        Assert.True(hidden.GetProperty("suppressed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("people").ValueKind);
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("values").ValueKind);
        var trend = Tile(await OkAsync(small, $"{Exec}/dashboard?companyId={r.Org.Company}"), "workforce_trend").GetProperty("series");
        Assert.Equal(JsonValueKind.Null, trend[trend.GetArrayLength() - 1].GetProperty("people").ValueKind); // two people this month: hidden
        Assert.All(trend.EnumerateArray(), m => Assert.True(m.GetProperty("people").ValueKind == JsonValueKind.Null || m.GetProperty("people").GetInt64() == 0, m.GetRawText())); // before they joined: zero

        await SetAsync(r, "hrm.exec.min_group_size", 2);
        var shown = Tile(await OkAsync(small, $"{Exec}/dashboard?companyId={r.Org.Company}"), "headcount");
        Assert.Equal(2, shown.GetProperty("people").GetInt64());
        Assert.Equal(2, (await OkAsync(small, $"{Exec}/dashboard?companyId={r.Org.Company}")).GetProperty("floor").GetInt32());

        // A value of 1 is lifted to the lowest floor of 2 (R-1393): a group of one person is never shown.
        await SetAsync(r, "hrm.exec.min_group_size", 1);
        Assert.Equal(2, (await OkAsync(small, $"{Exec}/dashboard?companyId={r.Org.Company}")).GetProperty("floor").GetInt32());
    }

    [Fact]
    public async Task S169c_FR_HRM_WSP_33_GHR_06_compensation_is_offered_only_with_the_salary_class_over_everyone_in_view_exact_and_logged()
    {
        var r = await SetUpAsync();
        var run = await _h.RowAsync("hrm.pay_runs", r.Org.Company, new Dictionary<string, object?> { ["kind"] = "regular", ["status"] = "calculated" }, Ct);
        foreach (var (employment, i) in r.People.Select((e, i) => (e, i)))
        {
            await _h.RowAsync("hrm.pay_results", r.Org.Company, new Dictionary<string, object?>
            {
                ["pay_run_id"] = run["id"], ["pay_period_id"] = run["pay_period_id"], ["employment_id"] = employment,
                ["gross"] = 100000.1250m + i, ["net"] = 90000.0625m, ["employer_cost"] = 5000.0001m,
            }, Ct);
        }

        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run["id"]);

        // The baseline executive: no salary class, so no tile and the drill-down is not found.
        Assert.DoesNotContain(Tile0(await OkAsync(r.Executive, $"{Exec}/dashboard?companyId={r.Org.Company}")), c => c == "compensation");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Executive, $"{Exec}/indicators/compensation?companyId={r.Org.Company}&level=department", Ct)).Status);

        // Salary class over part of the people only (department A's results): never the part passed off as the whole.
        var partly = await _h.UserAsync(Ct);
        var unitA = await _h.ScopeAsync("org_units", new { org_unit_ids = new[] { r.UnitA } }, Ct);
        await _h.AssignAsync(partly, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read", "hrm.pay_results.read"], [("hrm.executive_dashboard", "all"), ("hrm.pay_results", unitA)], [("*", "class:salary", "read_only")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.DoesNotContain(Tile0(await OkAsync(partly, $"{Exec}/dashboard?companyId={r.Org.Company}")), c => c == "compensation");

        // Salary class over everyone in view: exact totals, aggregated, not cacheable, and the view is in the access log.
        var paid = await _h.UserAsync(Ct);
        await _h.AssignAsync(paid, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read", "hrm.pay_results.read"], [("*", "all")], [("*", "class:salary", "read_only")]), null, _h.Today.AddDays(-1), null, Ct);
        var tile = Tile(await OkAsync(paid, $"{Exec}/dashboard?companyId={r.Org.Company}"), "compensation");
        Assert.Equal("1300079.625", tile.GetProperty("values").GetProperty("gross").GetString()); // 13 x 100000.125 + (0 + 1 + ... + 12)
        Assert.Equal("1170000.8125", tile.GetProperty("values").GetProperty("net").GetString());
        Assert.Equal("65000.0013", tile.GetProperty("values").GetProperty("employerCost").GetString());
        Assert.False(tile.GetProperty("cacheable").GetBoolean());
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_results' and 'gross' = any(fields)", Ct, paid) >= 1);
        var byDepartment = (await OkAsync(paid, $"{Exec}/indicators/compensation?companyId={r.Org.Company}&level=department")).GetProperty("groups");
        Assert.Equal("600015.75", Group(byDepartment, r.UnitA).GetProperty("values").GetProperty("gross").GetString()); // 6 x 100000.125 + (0 + ... + 5)
        Assert.True(Group(byDepartment, r.UnitB).GetProperty("suppressed").GetBoolean());
    }

    /// <summary>A pay group with a finished regular payroll for each period given, of the people given with these amounts (gross; net is 10 less, the employer pays 1).</summary>
    private async Task<(Guid Group, List<Guid> Runs)> PayGroupAsync(Rig r, string name, string currency, IReadOnlyList<Guid> people, params (DateOnly From, DateOnly To, decimal Gross, IReadOnlyList<Guid> Paid)[] paid)
    {
        var group = (Guid)(await _h.RowAsync("hrm.pay_groups", r.Org.Company, new Dictionary<string, object?> { ["currency_code"] = currency, ["name_i18n"] = JsonSerializer.Serialize(new { en = name }) }, Ct))["id"]!;
        await _h.ExecAsync("update hrm.employment_assignments set pay_group_id = $2 where employment_id = any($1)", Ct, people.ToArray(), group);
        var runs = new List<Guid>();
        foreach (var (from, to, gross, who) in paid)
        {
            var period = (Guid)(await _h.RowAsync("hrm.pay_periods", r.Org.Company, new Dictionary<string, object?>
            {
                ["pay_group_id"] = group, ["start_date"] = from, ["end_date"] = to, ["cut_off_date"] = to, ["payment_date"] = to, ["period_no"] = runs.Count + 1, ["tax_year"] = 2026,
            }, Ct))["id"]!;
            var run = (Guid)(await _h.RowAsync("hrm.pay_runs", r.Org.Company, new Dictionary<string, object?>
            {
                ["pay_group_id"] = group, ["pay_period_id"] = period, ["kind"] = "regular", ["status"] = "calculated", ["currency_code"] = currency,
            }, Ct))["id"]!;
            foreach (var employment in who)
            {
                await _h.RowAsync("hrm.pay_results", r.Org.Company, new Dictionary<string, object?>
                {
                    ["pay_run_id"] = run, ["pay_period_id"] = period, ["employment_id"] = employment, ["gross"] = gross, ["net"] = gross - 10m, ["employer_cost"] = 1m,
                }, Ct);
            }

            await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run);
            runs.Add(run);
        }

        return (group, runs);
    }

    [Fact]
    public async Task G33_FR_HRM_WSP_33_the_pay_totals_add_up_the_newest_payroll_of_every_pay_group_each_person_once_and_say_what_is_missing()
    {
        var r = await SetUpAsync();
        var (office, small, plant) = (r.People[..6], r.People[6..8], r.People[8..]);
        DateOnly D(int month, int day) => new(2026, month, day);

        // The office is paid for the month, the plant for half months; one person moved from the plant to the office on 1 November and is in the newest payroll of both. Two people have no payroll yet.
        await PayGroupAsync(r, "Office", "PKR", office, (D(10, 1), D(10, 31), 999m, office), (D(11, 1), D(11, 30), 1000m, office));
        await PayGroupAsync(r, "Plant", "PKR", plant, (D(10, 16), D(10, 31), 100.0125m, [.. plant, office[0]]));
        await PayGroupAsync(r, "Directors", "PKR", small);
        var paid = await _h.UserAsync(Ct);
        await _h.AssignAsync(paid, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read", "hrm.pay_results.read"], [("*", "all")], [("*", "class:salary", "read_only")]), null, _h.Today.AddDays(-1), null, Ct);
        var dashboard = $"{Exec}/dashboard?companyId={r.Org.Company}&codes=compensation";

        var tile = Tile(await OkAsync(paid, dashboard), "compensation");
        Assert.Equal("6500.0625", tile.GetProperty("values").GetProperty("gross").GetString()); // 6 x 1000 + 5 x 100.0125, not one of the two and nobody twice
        Assert.Equal("6390.0625", tile.GetProperty("values").GetProperty("net").GetString());
        Assert.Equal("11", tile.GetProperty("values").GetProperty("employerCost").GetString());
        Assert.Equal(11, tile.GetProperty("people").GetInt64());
        var about = tile.GetProperty("about");
        Assert.Equal(["2026-10-16/2026-10-31", "2026-11-01/2026-11-30"], about.GetProperty("periods").EnumerateArray().Select(p => p.GetProperty("from").GetString() + "/" + p.GetProperty("to").GetString()));
        Assert.Equal(0, about.GetProperty("notYetPaid").GetArrayLength()); // two people are under the floor of 5: counted, not named
        Assert.Equal(1, about.GetProperty("smallNotYetPaid").GetInt32());
        Assert.DoesNotContain("Directors", tile.GetRawText(), StringComparison.Ordinal);

        // Down to the departments the same results count, under the same pattern.
        var departments = (await OkAsync(paid, $"{Exec}/indicators/compensation?companyId={r.Org.Company}&level=department")).GetProperty("groups");
        Assert.Equal("6000", Group(departments, r.UnitA).GetProperty("values").GetProperty("gross").GetString());
        Assert.Equal("500.0625", Group(departments, r.UnitC).GetProperty("values").GetProperty("gross").GetString());

        await SetAsync(r, "hrm.exec.min_group_size", 2);
        var named = Tile(await OkAsync(paid, dashboard), "compensation");
        Assert.Equal("Directors", Assert.Single(named.GetProperty("about").GetProperty("notYetPaid").EnumerateArray()).GetProperty("name").GetProperty("en").GetString());
        Assert.Equal(0, named.GetProperty("about").GetProperty("smallNotYetPaid").GetInt32());
        WebAnswers.Same("executive-pay", named, "available", "currency", "gross", "net", "employerCost");

        // The salary right is asked for every result added up: with the office's alone there is no figure, not the readable part of it; and the shipped role of senior management reads no pay at all.
        var partly = await _h.UserAsync(Ct);
        var unitA = await _h.ScopeAsync("org_units", new { org_unit_ids = new[] { r.UnitA } }, Ct);
        await _h.AssignAsync(partly, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read", "hrm.pay_results.read"], [("hrm.executive_dashboard", "all"), ("hrm.pay_results", unitA)], [("*", "class:salary", "read_only")]), null, _h.Today.AddDays(-1), null, Ct);
        foreach (var user in new[] { partly, r.Executive })
        {
            Assert.DoesNotContain(Tile0(await OkAsync(user, dashboard)), c => c == "compensation");
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"{Exec}/indicators/compensation?companyId={r.Org.Company}&level=department", Ct)).Status);
        }
    }

    [Fact]
    public async Task R3583_FR_HRM_WSP_33_a_place_nobody_was_paid_in_says_so_instead_of_0_and_names_only_the_pay_groups_of_its_own_people()
    {
        var r = await SetUpAsync();
        var (office, small, plant) = (r.People[..6], r.People[6..8], r.People[8..]);
        DateOnly D(int month, int day) => new(2026, month, day);
        await PayGroupAsync(r, "Office", "PKR", office, (D(11, 1), D(11, 30), 1000m, office));
        await PayGroupAsync(r, "Plant", "PKR", plant);
        await PayGroupAsync(r, "Directors", "PKR", small);
        var paid = await _h.UserAsync(Ct);
        await _h.AssignAsync(paid, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read", "hrm.pay_results.read"], [("*", "all")], [("*", "class:salary", "read_only")]), null, _h.Today.AddDays(-1), null, Ct);
        string At(Guid unit) => $"{Exec}/dashboard?companyId={r.Org.Company}&codes=compensation&unitId={unit}";
        static List<string?> Missing(JsonElement tile) => [.. tile.GetProperty("about").GetProperty("notYetPaid").EnumerateArray().Select(g => g.GetProperty("name").GetProperty("en").GetString())];

        // Five people whose pay group has no finished payroll: no amount, no pay period, and the group by name.
        var plantTile = Tile(await OkAsync(paid, At(r.UnitC)), "compensation");
        Assert.False(plantTile.GetProperty("available").GetBoolean());
        Assert.Equal("no_payroll", plantTile.GetProperty("reason").GetString());
        Assert.False(plantTile.TryGetProperty("values", out _));
        Assert.Equal(["Plant"], Missing(plantTile));
        Assert.Equal(0, plantTile.GetProperty("about").GetProperty("periods").GetArrayLength());
        Assert.Equal(0, plantTile.GetProperty("about").GetProperty("smallNotYetPaid").GetInt32()); // the two directors work elsewhere
        WebAnswers.Same("executive-pay-none", plantTile, "available", "reason");
        var drill = await OkAsync(paid, $"{Exec}/indicators/compensation?companyId={r.Org.Company}&unitId={r.UnitC}&level=location");
        Assert.Equal("no_payroll", drill.GetProperty("reason").GetString());
        Assert.False(drill.TryGetProperty("groups", out _));

        // The office is paid: nothing of it is missing, and the groups of the other departments are not named here. The whole company names them.
        var officeTile = Tile(await OkAsync(paid, At(r.UnitA)), "compensation");
        Assert.Equal("6000", officeTile.GetProperty("values").GetProperty("gross").GetString());
        Assert.Empty(Missing(officeTile));
        Assert.Equal(0, officeTile.GetProperty("about").GetProperty("smallNotYetPaid").GetInt32());
        var whole = Tile(await OkAsync(paid, $"{Exec}/dashboard?companyId={r.Org.Company}&codes=compensation"), "compensation");
        Assert.Equal(["Plant"], Missing(whole));
        Assert.Equal(1, whole.GetProperty("about").GetProperty("smallNotYetPaid").GetInt32());

        // A second company in the same view, without a payroll of its own: named for all companies, never inside a department of the first.
        var other = await SetUpAsync();
        await PayGroupAsync(other, "Elsewhere", "PKR", other.People);
        Assert.DoesNotContain("Elsewhere", (await OkAsync(paid, $"{Exec}/dashboard?codes=compensation&unitId={r.UnitA}")).GetRawText(), StringComparison.Ordinal);
        Assert.Contains("Elsewhere", (await OkAsync(paid, $"{Exec}/dashboard?codes=compensation")).GetRawText(), StringComparison.Ordinal);

        // Several currencies in the company, and nobody of the department paid: the same words, not those about currencies.
        if (await _h.ScalarAsync<long>("select count(*) from ref.currencies where code = 'USD'", Ct) == 0)
        {
            await _h.RowAsync("ref.currencies", Guid.Empty, new Dictionary<string, object?> { ["code"] = "USD" }, Ct);
        }

        await PayGroupAsync(r, "Directors abroad", "USD", small, (D(11, 1), D(11, 30), 70m, small));
        var mixed = Tile(await OkAsync(paid, At(r.UnitC)), "compensation");
        Assert.Equal("no_payroll", mixed.GetProperty("reason").GetString());
        Assert.False(mixed.TryGetProperty("byCurrency", out _));
        Assert.Equal(["Plant"], Missing(mixed));
    }

    [Fact]
    public async Task G33_FR_HRM_WSP_33_pay_groups_of_different_currencies_are_two_figures_and_never_a_sum()
    {
        var r = await SetUpAsync();
        var (office, small, plant) = (r.People[..6], r.People[6..8], r.People[8..]);
        DateOnly D(int month, int day) => new(2026, month, day);
        string[] codes = ["PKR", "USD", "XTS"];
        foreach (var code in codes)
        {
            if (await _h.ScalarAsync<long>("select count(*) from ref.currencies where code = $1", Ct, code) == 0)
            {
                await _h.RowAsync("ref.currencies", Guid.Empty, new Dictionary<string, object?> { ["code"] = code }, Ct);
            }
        }

        await PayGroupAsync(r, "Office", codes[0], office, (D(11, 1), D(11, 30), 1000m, office));
        await PayGroupAsync(r, "Abroad", codes[1], plant, (D(11, 1), D(11, 30), 70m, plant));
        await PayGroupAsync(r, "Two people", codes[2], small, (D(11, 1), D(11, 30), 55m, small));
        var paid = await _h.UserAsync(Ct);
        await _h.AssignAsync(paid, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read", "hrm.pay_results.read"], [("*", "all")], [("*", "class:salary", "read_only")]), null, _h.Today.AddDays(-1), null, Ct);

        var tile = Tile(await OkAsync(paid, $"{Exec}/dashboard?companyId={r.Org.Company}&codes=compensation"), "compensation");
        Assert.False(tile.GetProperty("available").GetBoolean());
        Assert.Equal("mixed_currency", tile.GetProperty("reason").GetString());
        Assert.False(tile.TryGetProperty("values", out _));
        Assert.Equal([$"{codes[0]} 6000 6", $"{codes[1]} 350 5"], tile.GetProperty("byCurrency").EnumerateArray().Select(c =>
            $"{c.GetProperty("currency").GetString()} {c.GetProperty("values").GetProperty("gross").GetString()} {c.GetProperty("people").GetInt64()}"));
        Assert.True(tile.GetProperty("partial").GetBoolean()); // two people paid in a third currency: left out and said so, the currency not named
        Assert.DoesNotContain(codes[2], tile.GetRawText(), StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_results' and 'gross' = any(fields)", Ct, paid) >= 1);
        WebAnswers.Same("executive-pay-currencies", tile, "code", "available", "reason", "currency", "gross", "net", "employerCost");

        var drill = await OkAsync(paid, $"{Exec}/indicators/compensation?companyId={r.Org.Company}&level=department");
        Assert.False(drill.GetProperty("available").GetBoolean());
        Assert.False(drill.TryGetProperty("groups", out _));
    }

    private static IEnumerable<string?> Tile0(JsonElement dashboard) => dashboard.GetProperty("tiles").EnumerateArray().Select(t => t.GetProperty("code").GetString());

    [Fact]
    public async Task S169c_FR_HRM_WSP_30_MD_17_the_executive_map_needs_the_tenant_switch_the_map_permission_and_the_executive_workspace_and_every_view_is_logged()
    {
        var r = await SetUpAsync();
        var map = $"{Exec}/map?companyId={r.Org.Company}";

        // Without the map permission (the baseline executive): not offered, and the summary refuses.
        Assert.Equal("permission", (await OkAsync(r.Executive, $"{Exec}/dashboard?companyId={r.Org.Company}")).GetProperty("map").GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.Executive, map, Ct)).Status);

        // With the permission but the tenant switch off (the default, MD-17).
        var viewer = await _h.UserAsync(Ct);
        await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read", "hrm.location_map.executive"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal("switched_off", (await OkAsync(viewer, $"{Exec}/dashboard?companyId={r.Org.Company}")).GetProperty("map").GetProperty("reason").GetString());
        var off = await _h.GetAsync(viewer, map, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, off.Status);
        Assert.Contains("errors.hrm.location.executive_off", off.Body, StringComparison.Ordinal);

        // With the map permission and the switch but without the executive workspace.
        var noWorkspace = await _h.UserAsync(Ct);
        await _h.AssignAsync(noWorkspace, await _h.RoleAsync(Ct, ["hrm.location_map.executive"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        await SetAsync(r, "hrm.att.map_executive_enabled", true);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(noWorkspace, map, Ct)).Status);

        // All three: offered, aggregated per site, logged.
        var tile = (await OkAsync(viewer, $"{Exec}/dashboard?companyId={r.Org.Company}")).GetProperty("map");
        Assert.True(tile.GetProperty("offered").GetBoolean());
        Assert.Equal(0, tile.GetProperty("eventLevelCompanies").GetArrayLength());
        var shown = await OkAsync(viewer, map);
        Assert.Equal("aggregated", shown.GetProperty("level").GetString());
        Assert.False(shown.GetProperty("cacheable").GetBoolean());
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.location_evidence' and view_scope like 'executive_summary%'", Ct, viewer));

        // The company asks for a purpose: none is refused, one is kept with the view.
        await SetAsync(r, "hrm.att.evidence_purpose_required", true);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(viewer, map, Ct)).Status);
        await OkAsync(viewer, map + "&purpose=Quarterly%20review");
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and purpose = 'Quarterly review'", Ct, viewer));

        // Event level only by the setting and the attendance map permission.
        await SetAsync(r, "hrm.att.map_executive_level", "event");
        Assert.Equal(0, (await OkAsync(viewer, $"{Exec}/dashboard?companyId={r.Org.Company}")).GetProperty("map").GetProperty("eventLevelCompanies").GetArrayLength());
        var events = await _h.UserAsync(Ct);
        await _h.AssignAsync(events, await _h.RoleAsync(Ct, ["hrm.executive_dashboard.read", "hrm.location_map.executive", "hrm.location_map.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(r.Org.Company, (await OkAsync(events, $"{Exec}/dashboard?companyId={r.Org.Company}")).GetProperty("map").GetProperty("eventLevelCompanies")[0].GetGuid());
        Assert.Equal("event", (await OkAsync(events, map + "&purpose=Review")).GetProperty("level").GetString());
    }

    [Fact]
    public async Task S169c_FR_HRM_WSP_31_WSP_32_every_tile_carries_the_definition_of_the_definitions_page_and_says_what_may_be_kept_offline()
    {
        var r = await SetUpAsync();
        var d = await OkAsync(r.Executive, $"{Exec}/dashboard?companyId={r.Org.Company}");
        var definitions = (await OkAsync(r.Executive, $"{Exec}/definitions")).GetProperty("definitions").EnumerateArray().ToDictionary(x => x.GetProperty("code").GetString()!, x => x.GetRawText());
        Assert.True(d.TryGetProperty("generatedAt", out _));
        // The screen asks for each tile on its own (R-1398): the same tile, alone, with the same frame.
        var one = await OkAsync(r.Executive, $"{Exec}/dashboard?companyId={r.Org.Company}&codes=headcount");
        Assert.Equal("headcount", Assert.Single(one.GetProperty("tiles").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal(Tile(d, "headcount").GetProperty("people").GetInt64(), one.GetProperty("tiles")[0].GetProperty("people").GetInt64());
        Assert.Equal(d.GetProperty("floor").GetInt32(), one.GetProperty("floor").GetInt32());

        foreach (var tile in d.GetProperty("tiles").EnumerateArray())
        {
            var code = tile.GetProperty("code").GetString()!;
            Assert.Equal(definitions[code], tile.GetProperty("definition").GetRawText()); // one entry: the figure and its explanation cannot drift
            Assert.True(tile.GetProperty("cacheable").GetBoolean(), code); // aggregated and no pay figure
            Assert.True(tile.TryGetProperty("asOf", out _), code);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, null, "employee"), $"{Exec}/definitions", Ct)).Status);
    }
}
