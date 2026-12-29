#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Reports;

/// <summary>
/// The standard HR reports of slice S1.51a (FR-HRM-RPT-02, RPT-04, GHR-03, GHR-06) through the real API pipeline, the real access engine and a real PostgreSQL: the employee master and the strength
/// report agree on a seeded company, a past day reproduces the headcount of that day after later joiners and leavers, a manager sees only the team, a reader of another company sees nothing, a
/// date of birth the role may not read is blank and its birthday rows are not listed, document expiry follows the vault's field classes, and no view or answer has a pay or salary field.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class HrReportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Reports = "/api/hrm/hr-reports";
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

    private async Task<JsonElement> ReportAsync(Guid user, ReportOrg o, string code, string query = "")
    {
        var answer = await _h.GetAsync(user, $"{Reports}/{code}?companyId={o.Company}{query}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json.Clone();
    }

    private static List<JsonElement> Items(JsonElement report) => [.. report.GetProperty("items").EnumerateArray().Select(i => i.Clone())];

    private static string Id(JsonElement item, string name = "employmentId") => item.GetProperty(name).GetGuid().ToString();

    /// <summary>The person behind an employment, so a test can set what the hire form does not (birth date, gender).</summary>
    private Task<Guid> PersonOfAsync(Guid employment) => _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);

    private Task JoinedAsync(Guid employment, DateOnly joined) =>
        _h.ExecAsync("update hrm.employments set joining_date = $1, service_start_date = $1 where id = $2", Ct, joined, employment);

    private sealed record Staff(ReportOrg Org, Guid Manager, Guid ManagerUser, Guid Team1, Guid Team1User, Guid Team2, Guid Outsider, (Guid OrgUnit, Guid Branch) Second, Guid SecondUnitPerson);

    /// <summary>A manager with two reports, a person outside the team in another unit, and a second unit with one more person: five people, today.</summary>
    private async Task<Staff> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var second = await _h.PlaceAsync(o.Company, Ct);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        var (team1, team1User) = await o.HireAsync(manager: manager);
        var (team2, _) = await o.HireAsync(manager: manager);
        var (outsider, _) = await o.HireAsync();
        var (inSecond, _) = await o.HireAsync(place: second);
        return new Staff(o, manager, managerUser, team1, team1User, team2, outsider, second, inSecond);
    }

    [Fact]
    public async Task S151a_FR_HRM_RPT_02_the_employee_master_lists_everyone_in_scope_with_unit_names_totals_filters_and_search()
    {
        var s = await SetUpAsync();
        var master = await ReportAsync(s.Org.Hr, s.Org, "employee_master");
        var items = Items(master);
        Assert.Equal(5, items.Count);
        Assert.Equal(5, master.GetProperty("total").GetInt32());
        Assert.Equal(5, master.GetProperty("summary").GetProperty("type.permanent").GetInt32());
        Assert.All(items, i => Assert.False(string.IsNullOrEmpty(i.GetProperty("unitName").GetString()))); // names come through the kernel contract, not from a view join
        Assert.All(items, i => Assert.False(string.IsNullOrEmpty(i.GetProperty("branchName").GetString())));
        Assert.Equal(items.Select(i => i.GetProperty("employeeNo").GetString()).Order(StringComparer.Ordinal), items.Select(i => i.GetProperty("employeeNo").GetString()));

        Assert.Equal(4, Items(await ReportAsync(s.Org.Hr, s.Org, "employee_master", $"&unitId={s.Org.Place.OrgUnit}")).Count);
        Assert.Single(Items(await ReportAsync(s.Org.Hr, s.Org, "employee_master", $"&unitId={s.Second.OrgUnit}")));
        var number = items.First().GetProperty("employeeNo").GetString()!;
        Assert.Single(Items(await ReportAsync(s.Org.Hr, s.Org, "employee_master", $"&search={number}")));
        Assert.Empty(Items(await ReportAsync(s.Org.Hr, s.Org, "employee_master", "&kind=intern")));
        var paged = await ReportAsync(s.Org.Hr, s.Org, "employee_master", "&limit=2");
        Assert.Equal(2, Items(paged).Count);
        Assert.True(paged.GetProperty("more").GetBoolean());
        Assert.Equal(5, paged.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task S151a_FR_HRM_RPT_02_FR_HRM_GHR_03_the_strength_report_equals_the_employee_master_and_a_past_day_reproduces_that_days_headcount()
    {
        var s = await SetUpAsync();
        var today = s.Org.Today;

        // Later joiner and a leaver: the outsider left 30 days ago, the person in the second unit joined 10 days ago.
        await _h.ExecAsync("update hrm.employments set separation_date = $1, status = 'separated' where id = $2", Ct, today.AddDays(-30), s.Outsider);
        await JoinedAsync(s.SecondUnitPerson, today.AddDays(-10));

        async Task<(int Master, long Strength, Dictionary<string, long> ByUnit)> CountsAsync(DateOnly day)
        {
            var master = Items(await ReportAsync(s.Org.Hr, s.Org, "employee_master", $"&asOf={Iso(day)}&limit=500")).Count;
            var strength = await ReportAsync(s.Org.Hr, s.Org, "strength", $"&asOf={Iso(day)}&groupBy=unit");
            var groups = Items(strength).ToDictionary(i => i.GetProperty("groupId").GetGuid().ToString(), i => i.GetProperty("headcount").GetInt64());
            var sum = strength.GetProperty("summary").GetProperty("headcount").GetInt64();
            Assert.Equal(groups.Values.Sum(), sum);
            return (master, sum, groups.ToDictionary(g => g.Key, g => g.Value));
        }

        var now = await CountsAsync(today);
        Assert.Equal(4, now.Master); // the leaver is gone, the joiner is in
        Assert.Equal(4, now.Strength);
        Assert.Equal(3, now.ByUnit[s.Org.Place.OrgUnit.ToString()]);
        Assert.Equal(1, now.ByUnit[s.Second.OrgUnit.ToString()]);

        var before = await CountsAsync(today.AddDays(-40)); // the leaver still here, the joiner not yet
        Assert.Equal(4, before.Master);
        Assert.Equal(4, before.Strength);
        Assert.Equal(4, before.ByUnit[s.Org.Place.OrgUnit.ToString()]);
        Assert.False(before.ByUnit.ContainsKey(s.Second.OrgUnit.ToString()));

        var earlier = await CountsAsync(today.AddDays(-100)); // before anyone joined (hired 90 days ago)
        Assert.Equal(0, earlier.Master);
        Assert.Equal(0, earlier.Strength);

        // The names, the gender split and the other dimensions; an unknown grouping is refused.
        var byUnit = Items(await ReportAsync(s.Org.Hr, s.Org, "strength", "&groupBy=unit"));
        Assert.All(byUnit, g => Assert.False(string.IsNullOrEmpty(g.GetProperty("name").GetString())));
        Assert.Equal(4, byUnit.Sum(g => g.GetProperty("male").GetInt64() + g.GetProperty("female").GetInt64() + g.GetProperty("other").GetInt64()));
        Assert.Equal(4, Items(await ReportAsync(s.Org.Hr, s.Org, "strength", "&groupBy=branch")).Sum(g => g.GetProperty("headcount").GetInt64()));
        Assert.Equal(4, Items(await ReportAsync(s.Org.Hr, s.Org, "strength", "&groupBy=grade")).Sum(g => g.GetProperty("headcount").GetInt64()));
        Assert.Equal(4, Items(await ReportAsync(s.Org.Hr, s.Org, "strength", "&groupBy=location")).Sum(g => g.GetProperty("headcount").GetInt64()));
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(s.Org.Hr, $"{Reports}/strength?companyId={s.Org.Company}&groupBy=colour", Ct)).Status);
    }

    [Fact]
    public async Task S151a_FR_HRM_RPT_04_a_manager_sees_only_the_team_an_employee_may_run_none_and_another_companys_reader_sees_nothing()
    {
        var s = await SetUpAsync();
        var team = Items(await ReportAsync(s.ManagerUser, s.Org, "employee_master", "&limit=500"));
        Assert.Equal(new[] { s.Team1.ToString(), s.Team2.ToString() }.Order(StringComparer.Ordinal), team.Select(r => Id(r)).Order(StringComparer.Ordinal));
        var strength = await ReportAsync(s.ManagerUser, s.Org, "strength");
        Assert.Equal(2, strength.GetProperty("summary").GetProperty("headcount").GetInt64()); // a count equals the list behind it

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(s.Team1User, "/api/hrm/report-catalogue", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(s.Team1User, $"{Reports}/employee_master", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(s.Org.Hr, $"{Reports}/payroll", Ct)).Status);

        var other = await _h.CompanyAsync(Ct);
        var viewer = await _h.UserAsync(Ct);
        await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read", "hrm.employment_events.read", "hrm.employee_documents.read"], [("*", "all")]), other, _h.Today.AddDays(-1), null, Ct);
        foreach (var code in new[] { "employee_master", "strength", "movements", "celebrations", "document_expiry" })
        {
            var answer = await ReportAsync(viewer, s.Org, code, "&days=366");
            Assert.Empty(Items(answer));
        }
    }

    [Fact]
    public async Task S151a_FR_HRM_RPT_04_FR_HRM_GHR_06_a_date_of_birth_the_role_may_not_read_is_blank_and_its_birthday_rows_are_not_listed()
    {
        var s = await SetUpAsync();
        var person = await PersonOfAsync(s.Team1);
        var today = s.Org.Today;
        var birthday = today.AddDays(5).AddYears(-30);
        await _h.ExecAsync("update hrm.persons set date_of_birth = $1 where id = $2", Ct, birthday, person);

        var reader = await _h.UserAsync(Ct);
        var blind = await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read"], [("*", "all")], [("hrm.persons", "class:personal", "hidden")]);
        await _h.AssignAsync(reader, blind, null, today.AddDays(-1), null, Ct);

        var hr = Items(await ReportAsync(s.Org.Hr, s.Org, "employee_master", $"&search={await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, s.Team1)}")).Single();
        Assert.Equal(Iso(birthday), hr.GetProperty("dateOfBirth").GetString());
        var restricted = Items(await ReportAsync(reader, s.Org, "employee_master", $"&search={await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, s.Team1)}")).Single();
        Assert.Equal(JsonValueKind.Null, restricted.GetProperty("dateOfBirth").ValueKind);

        // Birthdays: HR sees the birthday five days ahead with the age reached; the restricted reader sees no birthday row at all (the date would be the personal field).
        var hrBirthdays = Items(await ReportAsync(s.Org.Hr, s.Org, "celebrations", "&days=10&kind=birthday"));
        var mine = hrBirthdays.Single(r => Id(r) == s.Team1.ToString());
        Assert.Equal(Iso(today.AddDays(5)), mine.GetProperty("nextDate").GetString());
        Assert.Equal(30, mine.GetProperty("years").GetInt32());
        Assert.Empty(Items(await ReportAsync(reader, s.Org, "celebrations", "&days=10&kind=birthday")));
        Assert.DoesNotContain(Items(await ReportAsync(reader, s.Org, "celebrations", "&days=366")), r => r.GetProperty("kind").GetString() == "birthday");
    }

    [Fact]
    public async Task S151a_FR_HRM_RPT_02_birthdays_and_anniversaries_fall_in_order_of_the_day_inside_the_window_and_across_new_year()
    {
        var s = await SetUpAsync();
        var today = s.Org.Today;
        var soon = today.AddDays(3);
        var later = today.AddDays(8);
        await _h.ExecAsync("update hrm.persons set date_of_birth = $1 where id = $2", Ct, later.AddYears(-40), await PersonOfAsync(s.Team1));
        await JoinedAsync(s.Team2, soon.AddYears(-4));
        await _h.ExecAsync("update hrm.persons set date_of_birth = null where id = any($1)", Ct, new[] { await PersonOfAsync(s.Team2), await PersonOfAsync(s.Outsider), await PersonOfAsync(s.SecondUnitPerson), await PersonOfAsync(s.Manager) });
        await JoinedAsync(s.Manager, today.AddDays(-200));
        await JoinedAsync(s.Outsider, today.AddDays(-200));
        await JoinedAsync(s.SecondUnitPerson, today.AddDays(-200));

        var window = Items(await ReportAsync(s.Org.Hr, s.Org, "celebrations", "&days=10"));
        Assert.Equal(new[] { "work_anniversary", "birthday" }, window.Select(r => r.GetProperty("kind").GetString()));
        Assert.Equal(new[] { Iso(soon), Iso(later) }, window.Select(r => r.GetProperty("nextDate").GetString()));
        Assert.Equal(4, window[0].GetProperty("years").GetInt32());
        Assert.Single(Items(await ReportAsync(s.Org.Hr, s.Org, "celebrations", "&days=5")));
        Assert.Empty(Items(await ReportAsync(s.Org.Hr, s.Org, "celebrations", "&days=2")));
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(s.Org.Hr, $"{Reports}/celebrations?companyId={s.Org.Company}&days=400", Ct)).Status);

        // A window that starts later: only what falls on or after its first day.
        var from = Iso(soon.AddDays(1));
        var next = Items(await ReportAsync(s.Org.Hr, s.Org, "celebrations", $"&from={from}&days=10"));
        Assert.Contains(next, r => r.GetProperty("kind").GetString() == "birthday" && Id(r) == s.Team1.ToString());
        Assert.DoesNotContain(next, r => r.GetProperty("kind").GetString() == "work_anniversary" && r.GetProperty("nextDate").GetString() == Iso(soon));
    }

    [Fact]
    public async Task S151a_FR_HRM_RPT_02_movements_list_joiners_and_other_events_in_the_period_by_group_with_the_unit_of_the_day()
    {
        var s = await SetUpAsync();
        var today = s.Org.Today;
        var all = await ReportAsync(s.Org.Hr, s.Org, "movements", $"&from={Iso(today.AddDays(-120))}&to={Iso(today)}");
        var items = Items(all);
        Assert.Equal(5, items.Count);
        Assert.All(items, i => Assert.Equal("joiner", i.GetProperty("movement").GetString()));
        Assert.Equal(5, all.GetProperty("summary").GetProperty("movement.joiner").GetInt32());
        Assert.All(items, i => Assert.False(string.IsNullOrEmpty(i.GetProperty("unitName").GetString())));

        await _h.RowAsync("hrm.employment_events", s.Org.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = s.Team1, ["kind"] = "promotion", ["status"] = "effective", ["effective_date"] = today.AddDays(-5), ["reason_code"] = "merit",
        }, Ct);
        await _h.RowAsync("hrm.employment_events", s.Org.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = s.Team1, ["kind"] = "salary_revision", ["status"] = "effective", ["effective_date"] = today.AddDays(-4), ["reason_code"] = "annual",
        }, Ct);

        var inRange = await ReportAsync(s.Org.Hr, s.Org, "movements", $"&from={Iso(today.AddDays(-10))}&to={Iso(today)}");
        var promoted = Items(inRange).Single();
        Assert.Equal("promotion", promoted.GetProperty("movement").GetString()); // the salary revision is not a movement
        Assert.Equal(1, inRange.GetProperty("total").GetInt32());
        Assert.Single(Items(await ReportAsync(s.Org.Hr, s.Org, "movements", $"&from={Iso(today.AddDays(-120))}&to={Iso(today)}&kind=promotion")));
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(s.Org.Hr, $"{Reports}/movements?companyId={s.Org.Company}&from=2026-02-01&to=2026-01-01", Ct)).Status);

        // R-3264 (gap B65): the shipped manager role reads its team's movements, without the reason, which stays with whoever reads the employment events.
        var team = Items(await ReportAsync(s.ManagerUser, s.Org, "movements", $"&from={Iso(today.AddDays(-120))}&to={Iso(today)}"));
        Assert.Equal(new[] { s.Team1, s.Team1, s.Team2 }.Select(x => x.ToString()).Order(StringComparer.Ordinal), team.Select(i => Id(i)).Order(StringComparer.Ordinal));
        Assert.All(team, i => Assert.Equal(JsonValueKind.Null, i.GetProperty("reasonCode").ValueKind));
        Assert.All(team, i => Assert.False(string.IsNullOrEmpty(i.GetProperty("firstName").GetString())));
        Assert.All(items, i => Assert.False(string.IsNullOrEmpty(i.GetProperty("reasonCode").GetString()))); // HR's stay whole

        // Whoever left belongs to no team any more; the last manager still sees that they left. Somebody else's leaver is not shown.
        foreach (var left in new[] { s.Team2, s.Outsider })
        {
            await _h.ExecAsync("update hrm.employment_assignments set valid_to = $1 where employment_id = $2", Ct, today.AddDays(-2), left);
            await _h.ExecAsync("update hrm.employments set separation_date = $1, status = 'separated' where id = $2", Ct, today.AddDays(-3), left);
            await _h.RowAsync("hrm.employment_events", s.Org.Company, new Dictionary<string, object?>
            {
                ["employment_id"] = left, ["kind"] = "separation", ["status"] = "effective", ["effective_date"] = today.AddDays(-2), ["reason_code"] = "resignation",
            }, Ct);
        }

        var exits = await ReportAsync(s.ManagerUser, s.Org, "movements", $"&from={Iso(today.AddDays(-10))}&to={Iso(today)}&kind=exit");
        Assert.Equal(s.Team2.ToString(), Id(Assert.Single(Items(exits))));
        Assert.Equal(1, exits.GetProperty("summary").GetProperty("movement.exit").GetInt32());
        Assert.Equal(2, Items(await ReportAsync(s.Org.Hr, s.Org, "movements", $"&from={Iso(today.AddDays(-10))}&to={Iso(today)}&kind=exit")).Count);

        // The last manager needs the right to the report in this company: the right for another one opens nobody here (R-3614).
        await _h.ExecAsync("update iam.user_roles set company_id = $2 where user_id = $1", Ct, s.ManagerUser, await _h.CompanyAsync(Ct));
        Assert.Empty(Items(await ReportAsync(s.ManagerUser, s.Org, "movements", $"&from={Iso(today.AddDays(-10))}&to={Iso(today)}&kind=exit")));
    }

    [Fact]
    public async Task S151a_FR_HRM_RPT_02_FR_HRM_GHR_06_document_expiry_lists_expired_and_expiring_papers_and_hides_the_types_the_role_may_not_see()
    {
        var s = await SetUpAsync();
        var today = s.Org.Today;
        async Task PaperAsync(Guid employment, string type, DateOnly expiry) =>
            await _h.RowAsync("hrm.employee_documents", s.Org.Company, new Dictionary<string, object?>
            {
                ["employment_id"] = employment, ["document_type"] = type, ["status"] = "verified", ["expiry_date"] = expiry,
            }, Ct);

        await PaperAsync(s.Team1, "cnic", today.AddDays(10));
        await PaperAsync(s.Team2, "passport", today.AddDays(-5));
        await PaperAsync(s.Outsider, "cnic", today.AddDays(200));

        var hr = await ReportAsync(s.Org.Hr, s.Org, "document_expiry");
        var rows = Items(hr);
        Assert.Equal(2, rows.Count); // the paper expiring in 200 days is outside the default 60 days
        Assert.Equal(new[] { -5, 10 }, rows.Select(r => r.GetProperty("daysToExpiry").GetInt32()));
        Assert.All(rows, r => Assert.False(string.IsNullOrEmpty(r.GetProperty("unitName").GetString())));
        Assert.Equal(3, Items(await ReportAsync(s.Org.Hr, s.Org, "document_expiry", "&days=366")).Count);
        Assert.Single(Items(await ReportAsync(s.Org.Hr, s.Org, "document_expiry", "&kind=passport")));
        Assert.Single(Items(await ReportAsync(s.Org.Hr, s.Org, "document_expiry", $"&from={Iso(today)}&days=366&to={Iso(today.AddDays(30))}")));

        // A role that may not read personal papers sees none of them; the manager has no read grant on papers at all.
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employee_documents.read"], [("*", "all")], [("hrm.employee_documents", "class:personal", "hidden"), ("hrm.employee_documents", "class:restricted", "hidden")]), null, today.AddDays(-1), null, Ct);
        Assert.Empty(Items(await ReportAsync(reader, s.Org, "document_expiry", "&days=366")));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(s.ManagerUser, $"{Reports}/document_expiry?companyId={s.Org.Company}", Ct)).Status); // the report also needs the vault's read right
    }

    [Fact]
    public async Task S151a_FR_HRM_RPT_02_the_catalogue_lists_only_the_reports_the_caller_may_open_with_their_export_types()
    {
        var s = await SetUpAsync();
        var hr = (await _h.GetAsync(s.Org.Hr, "/api/hrm/report-catalogue", Ct)).Json.GetProperty("entries");
        var codes = hr.EnumerateArray().Select(e => e.GetProperty("code").GetString()!).ToList();
        foreach (var expected in new[] { "hr.employee_master", "hr.strength", "hr.movements", "hr.celebrations", "hr.document_expiry", "leave.balance_summary", "att.muster_daily", "pay.register" })
        {
            Assert.Contains(expected, codes);
        }

        var master = hr.EnumerateArray().Single(e => e.GetProperty("code").GetString() == "hr.employee_master");
        Assert.Equal("hrm.rpt_hr_employee_master", master.GetProperty("exportType").GetString());
        Assert.Equal("hrm.reports.hr.read", master.GetProperty("permission").GetString());
        Assert.Contains("employeeNo", master.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));

        // A line manager holds the HR report permission and the attendance one, but not the leave, payroll or pay reports of this catalogue.
        var manager = (await _h.GetAsync(s.ManagerUser, "/api/hrm/report-catalogue", Ct)).Json.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("code").GetString()!).ToList();
        Assert.Contains("hr.employee_master", manager);
        Assert.Contains("att.muster_daily", manager);
        Assert.DoesNotContain("pay.register", manager);

        // R-3264 (gap B65): the report of expiring papers is offered to whoever may read papers of others, never to a manager who, as an employee, reads only their own.
        Assert.DoesNotContain("hr.document_expiry", manager);
        await _h.AssignAsync(s.ManagerUser, await _h.RoleIdAsync("employee", Ct), null, s.Org.Today.AddDays(-1), null, Ct);
        manager = [.. (await _h.GetAsync(s.ManagerUser, "/api/hrm/report-catalogue", Ct)).Json.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("code").GetString()!)];
        Assert.Contains("hr.movements", manager);
        Assert.DoesNotContain("hr.document_expiry", manager);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(s.ManagerUser, $"{Reports}/document_expiry?companyId={s.Org.Company}", Ct)).Status);
    }

    [Fact]
    public async Task S151a_FR_HRM_GHR_06_FR_HRM_RPT_04_no_hr_report_view_and_no_report_column_has_a_pay_or_salary_field_and_a_view_cannot_be_written()
    {
        var s = await SetUpAsync();
        var columns = await _h.ScalarAsync<string[]>("select array_agg(table_name || '.' || column_name order by table_name, ordinal_position) from information_schema.columns where table_schema = 'hrm' and table_name like 'rpt\\_hr\\_%'", Ct);
        Assert.True(columns.Length > 50, "the views exist");
        var forbidden = new[] { "salary", "pay", "wage", "amount", "rate", "ctc", "bonus", "deduction", "allowance", "gross", "net_", "compensation", "bank", "iban", "tax" };
        Assert.All(columns, c => Assert.DoesNotContain(forbidden, f => c.Split('.')[1].Contains(f, StringComparison.OrdinalIgnoreCase)));

        // The views read HR tables only: no other schema is named in any view's definition (D-10, CR-113).
        var foreign = await _h.ScalarAsync<long>("select count(*) from pg_views where schemaname = 'hrm' and viewname like 'rpt\\_hr\\_%' and (definition ~* '\\m(org|iam|ntf|doc|wf|cfg|itg|ref|aud)\\.[a-z_]+')", Ct);
        Assert.Equal(0, foreign);

        foreach (var code in new[] { "employee_master", "strength", "movements", "celebrations", "document_expiry" })
        {
            var answer = await ReportAsync(s.Org.Hr, s.Org, code, "&days=366");
            Assert.All(answer.GetProperty("items").EnumerateArray().SelectMany(i => i.EnumerateObject().Select(p => p.Name)).Distinct(), name => Assert.DoesNotContain(forbidden, f => name.Contains(f, StringComparison.OrdinalIgnoreCase)));
        }

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("insert into hrm.rpt_hr_employees (company_id) values (gen_random_uuid())", Ct));
        Assert.Contains("view", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
