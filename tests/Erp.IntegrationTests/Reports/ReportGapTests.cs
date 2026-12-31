#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Reports;

/// <summary>
/// Reports: files, delivery and missing reports (G35, CR-267, R-3941 to R-3949), through the real API and the real export engine with the shipped roles: names and the company's own time in files, exits by the last working
/// day, the three attendance reports that were missing, schedules of HR and the role for the maps of senior management.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ReportGapTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Attendance = "/api/hrm/attendance/reports";
    private const string Exports = "/api/itg/exports";
    private const string Schedules = "/api/itg/scheduled-reports";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Iso(DateOnly d) => ReportOrg.Iso(d);

    private async Task<string> FileAsync(Guid user, Guid company, string source, object query, string[] columns)
    {
        var asked = await _h.PostAsync(user, Exports, new { reason = "TEST reason", source, query, format = "csv", companyId = company, language = "en", columns = columns.Select(c => new { field = c, label = c }).ToArray() }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var file = await client.GetAsync(new Uri($"{Exports}/{id}/download", UriKind.Relative), Ct);
        Assert.True(file.StatusCode == HttpStatusCode.OK, (await _h.GetAsync(user, $"{Exports}/{id}", Ct)).Body);
        return Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
    }

    private async Task<JsonElement> ReadAsync(Guid user, string address)
    {
        var answer = await _h.GetAsync(user, address, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, address + " " + answer.Body);
        return answer.Json.Clone();
    }

    private static List<JsonElement> Items(JsonElement report) => [.. report.GetProperty("items").EnumerateArray().Select(i => i.Clone())];

    // ------------------------------------------------------------------ B168

    [Trait("Requirement", "FR-HRM-RPT-05")]
    [Trait("Requirement", "FR-HRM-LVE-10")]
    [Trait("Requirement", "FR-ADM-DAT-04")]
    [Trait("Requirement", "FR-HRM-RPT-06")]
    [Trait("Requirement", "FR-HRM-TFA-58")]
    [Trait("Requirement", "FR-HRM-REC-14")]
    [Fact]
    public async Task G35_B168_a_file_shows_the_names_of_department_and_place_and_the_time_of_the_company_whose_zone_the_heading_names()
    {
        var o = await ReportOrg.CreateAsync(_h);
        var shift = await o.ShiftAsync("09:00", "18:00");
        var day = o.Today.AddDays(-4);
        var (person, _) = await o.HireAsync();
        await o.RosterAsync(person, shift, day);
        await o.PunchAsync(person, (ReportOrg.At(day, "09:02"), "in"), (ReportOrg.At(day, "18:00"), "out"));
        await o.ProcessAsync(person, day, day);
        var unit = await _h.ScalarAsync<string>("select name_i18n ->> 'en' from org.org_units where id = $1", Ct, o.Place.OrgUnit);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");

        var muster = await FileAsync(hr, o.Company, "hrm.rpt_att_muster_daily", new { companyId = o.Company, from = Iso(day), to = Iso(day) }, ["employeeNo", "orgUnitId", "workDate", "firstIn", "lastOut"]);
        Assert.Contains("firstIn (Asia/Karachi)", muster, StringComparison.Ordinal);
        Assert.Contains($"{Iso(day)} 09:02,{Iso(day)} 18:00", muster, StringComparison.Ordinal);
        Assert.Contains(unit, muster, StringComparison.Ordinal);
        Assert.DoesNotContain(o.Place.OrgUnit.ToString(), muster, StringComparison.Ordinal);
        Assert.DoesNotContain("workDate (", muster, StringComparison.Ordinal); // a day has no zone

        // The leave reports alike: the same helper, asked by the leave readers.
        var leave = await FileAsync(hr, o.Company, "hrm.rpt_leave_pending_requests", new { companyId = o.Company }, ["employeeNo", "orgUnitId", "requestedAt"]);
        Assert.Contains("requestedAt (Asia/Karachi)", leave, StringComparison.Ordinal);

        // And those of the tasks and of recruitment, which have their button since (B169).
        Assert.Contains("dueAt (Asia/Karachi)", await FileAsync(hr, o.Company, "hrm.rpt_tfa_overdue", new { companyId = o.Company }, ["taskNo", "dueAt"]), StringComparison.Ordinal);
        Assert.Contains("approvedAt (Asia/Karachi)", await FileAsync(hr, o.Company, "hrm.rpt_rec_time_to_fill", new { companyId = o.Company }, ["requisitionNo", "approvedAt"]), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ B172

    [Trait("Requirement", "FR-HRM-RPT-01")]
    [Trait("Requirement", "FR-HRM-RPT-02")]
    [Fact]
    public async Task G35_B172_who_works_until_the_last_day_of_a_month_leaves_in_that_month_in_the_list_on_the_dashboard_and_in_the_attrition()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (leaver, _) = await o.HireAsync();
        await o.HireAsync();
        var first = new DateOnly(o.Today.Year, o.Today.Month, 1);
        var last = first.AddDays(-1); // the last day of the month before this one
        await _h.ExecAsync("update hrm.employments set joining_date = $1, service_start_date = $1 where company_id = $2", Ct, last.AddYears(-1), o.Company);
        await _h.ExecAsync("update hrm.employment_assignments set valid_from = $1 where company_id = $2", Ct, last.AddYears(-1), o.Company);
        await _h.ExecAsync("update hrm.employments set separation_date = $1, status = 'separated' where id = $2", Ct, last, leaver);
        await _h.RowAsync("hrm.employment_events", o.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = leaver, ["kind"] = "separation", ["status"] = "effective", ["effective_date"] = first, ["reason_code"] = "resignation",
        }, Ct);
        var before = new DateOnly(last.Year, last.Month, 1);
        async Task<JsonElement> ExitsAsync(DateOnly from, DateOnly to) => await ReadAsync(o.Hr, $"/api/hrm/hr-reports/movements?companyId={o.Company}&from={Iso(from)}&to={Iso(to)}&kind=exit");

        var row = Assert.Single(Items(await ExitsAsync(before, last)));
        Assert.Equal(Iso(last), row.GetProperty("effectiveDate").GetString());
        Assert.Empty(Items(await ExitsAsync(first, o.Today)));

        var dashboard = (await ReadAsync(o.Hr, $"/api/hrm/hr-dashboard?companyId={o.Company}&from={Iso(before)}&to={Iso(last)}")).GetProperty("tiles");
        var month = Assert.Single(dashboard.GetProperty("movements").GetProperty("months").EnumerateArray());
        Assert.Equal(1, month.GetProperty("exits").GetInt64());
        var attrition = dashboard.GetProperty("attrition");
        Assert.Equal(1, attrition.GetProperty("leavers").GetInt64());
        Assert.Equal(2, attrition.GetProperty("closing").GetInt64()); // the headcount of a day stays as it was: somebody is there on the last working day
        Assert.Equal("50.00", attrition.GetProperty("ratePercent").GetString());
        var next = (await ReadAsync(o.Hr, $"/api/hrm/hr-dashboard?companyId={o.Company}&from={Iso(first)}&to={Iso(o.Today)}")).GetProperty("tiles").GetProperty("attrition");
        Assert.Equal((0L, 1L), (next.GetProperty("leavers").GetInt64(), next.GetProperty("closing").GetInt64()));
    }

    // ------------------------------------------------------------------ B173

    [Trait("Requirement", "FR-HRM-RPT-05")]
    [Trait("Requirement", "FR-HRM-ATT-19")]
    [Fact]
    public async Task G35_B173_the_corrections_report_says_who_decided_and_after_how_many_hours_and_a_manager_sees_the_team_only()
    {
        var o = await ReportOrg.CreateAsync(_h);
        ReportOrg.AvoidMidnight(_h);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        var (person, personUser) = await o.HireAsync(manager: manager);
        var (outsider, _) = await o.HireAsync();
        var day = o.Today.AddDays(-3);
        async Task<Guid> AskAsync(Guid by, Guid employment)
        {
            var made = await _h.PostAsync(by, "/api/hrm/attendance/regularization-requests", new { employmentId = employment, workDate = Iso(day), requestedIn = ReportOrg.At(day, "09:00"), requestedOut = ReportOrg.At(day, "18:00"), reason = "The clock was off" }, Ct);
            Assert.True((int)made.Status < 300, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        var decided = await AskAsync(personUser, person);
        var waiting = await AskAsync(o.Hr, outsider);
        await _h.ExecAsync("update hrm.regularization_requests set created_at = $2 where id = $1", Ct, waiting, _h.Clock.UtcNow.AddDays(-2));

        // The decision is the last change of the request: by the manager, two and a half hours after it was asked.
        await _h.ExecAsync("update hrm.regularization_requests set status = 'approved', updated_at = created_at + interval '150 minutes', updated_by = $2 where id = $1", Ct, decided, managerUser);
        var report = await ReadAsync(o.Hr, $"{Attendance}/corrections?companyId={o.Company}&from={Iso(day)}&to={Iso(day)}");
        Assert.Equal(2, Items(report).Count);
        Web.WebAnswers.Same("report-corrections", report, "status"); // the page is tested with these very answers (R-3441)
        var one = Items(report).Single(i => i.GetProperty("employmentId").GetGuid() == person);
        Assert.Equal(("approved", 2.5m), (one.GetProperty("status").GetString(), one.GetProperty("decisionHours").GetDecimal()));
        Assert.Equal(await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, manager), one.GetProperty("decidedByNo").GetString());
        Assert.Equal(JsonValueKind.Null, one.GetProperty("ageDays").ValueKind);
        var open = Items(report).Single(i => i.GetProperty("employmentId").GetGuid() == outsider);
        Assert.Equal((2, JsonValueKind.Null), (open.GetProperty("ageDays").GetInt32(), open.GetProperty("decidedAt").ValueKind));
        Assert.Equal(3, report.GetProperty("summary").GetProperty("averageDecisionHours").GetInt64()); // 2.5, half away from zero
        Assert.DoesNotContain("The clock was off", report.GetRawText(), StringComparison.Ordinal);

        var team = Items(await ReadAsync(managerUser, $"{Attendance}/corrections?companyId={o.Company}&from={Iso(day)}&to={Iso(day)}"));
        Assert.Equal(person, Assert.Single(team).GetProperty("employmentId").GetGuid());
        Assert.Empty(Items(await ReadAsync(o.Hr, $"{Attendance}/corrections?companyId={o.Company}&from={Iso(day)}&to={Iso(day)}&status=rejected")));
        var file = await FileAsync(await _h.UserAsync(Ct, null, "hr_admin"), o.Company, "hrm.rpt_att_corrections", new { companyId = o.Company, from = Iso(day), to = Iso(day) }, ["employeeNo", "status", "requestedAt", "decidedAt", "decisionHours"]);
        Assert.Contains("decidedAt (Asia/Karachi)", file, StringComparison.Ordinal);
        Assert.Contains(",2.5", file, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-RPT-05")]
    [Trait("Requirement", "FR-HRM-ATT-39")]
    [Fact]
    public async Task G35_B173_the_field_duty_report_lists_assignments_and_waiting_requests_each_by_the_right_to_its_own_table()
    {
        var o = await ReportOrg.CreateAsync(_h);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        var (person, personUser) = await o.HireAsync(manager: manager);
        var (outsider, outsiderUser) = await o.HireAsync();
        var shift = await o.ShiftAsync("09:00", "18:00");
        var day = o.Today.AddDays(-3);
        await o.RosterAsync(person, shift, day, day.AddDays(1));
        await o.PunchAsync(person, (ReportOrg.At(day, "09:00"), "in"), (ReportOrg.At(day, "18:00"), "out"));
        await o.ProcessAsync(person, day, day.AddDays(1));
        var system = Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId;
        await _h.ExecAsync("""
            insert into hrm.field_duty_assignments (id, company_id, employment_id, status, valid_from, valid_to, site_ids, area_point, area_radius_m, approved_by, approved_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'active', $4, $5, '[]'::jsonb, '\x01'::bytea, 100, $6, now(), now(), $6, now(), $6)
            """, Ct, Guid.CreateVersion7(), o.Company, person, day, day.AddDays(2), system);

        // Asked for a day that begins in world time on the day before: the report counts days in the company's zone.
        var ahead = o.Today.AddDays(5);
        foreach (var (user, employment) in new[] { (personUser, person), (outsiderUser, outsider) })
        {
            var asked = await _h.PostAsync(user, "/api/hrm/attendance/duty-requests", new { employmentId = employment, kind = "field_duty", startDate = Iso(ahead), endDate = Iso(ahead), purpose = "Visit" }, Ct);
            Assert.True((int)asked.Status < 300, asked.Body);
        }

        var all = await ReadAsync(o.Hr, $"{Attendance}/field_duty?companyId={o.Company}");
        Assert.Equal(3, Items(all).Count);
        Web.WebAnswers.Same("report-field-duty", all, "status", "origin");
        var duty = Items(all).Single(i => i.GetProperty("status").GetString() == "approved");
        Assert.Equal((Iso(day), Iso(day.AddDays(1)), "assigned", true), (duty.GetProperty("firstDay").GetString(), duty.GetProperty("lastDay").GetString(), duty.GetProperty("origin").GetString(), duty.GetProperty("hasArea").GetBoolean()));
        Assert.Equal((1L, 1L), (duty.GetProperty("attendedDays").GetInt64(), duty.GetProperty("absentDays").GetInt64()));
        var waiting = Items(all).Where(i => i.GetProperty("status").GetString() == "waiting").ToList();
        Assert.All(waiting, w => Assert.Equal((Iso(ahead), Iso(ahead)), (w.GetProperty("firstDay").GetString(), w.GetProperty("lastDay").GetString())));
        Assert.DoesNotContain("Visit", all.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("area", string.Join(',', duty.EnumerateObject().Select(p => p.Name).Where(n => n != "hasArea")), StringComparison.OrdinalIgnoreCase); // that there is one, never where

        // A manager sees the team; somebody whose role reads the assignments and not the requests sees no request.
        Assert.Equal(2, Items(await ReadAsync(managerUser, $"{Attendance}/field_duty?companyId={o.Company}")).Count);
        var half = await _h.UserAsync(Ct);
        await _h.AssignAsync(half, await _h.RoleAsync(Ct, ["hrm.attendance_reports.read", "hrm.field_duty_assignments.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal("approved", Assert.Single(Items(await ReadAsync(half, $"{Attendance}/field_duty?companyId={o.Company}"))).GetProperty("status").GetString());
        Assert.Empty(Items(await ReadAsync(o.Hr, $"{Attendance}/field_duty?companyId={o.Company}&from={Iso(ahead.AddDays(1))}&to={Iso(ahead.AddDays(9))}")));
    }

    [Trait("Requirement", "FR-HRM-RPT-05")]
    [Fact]
    public async Task G35_B173_attendance_per_day_and_place_counts_for_the_whole_company_only_and_names_nobody()
    {
        var o = await ReportOrg.CreateAsync(_h);
        var shift = await o.ShiftAsync("09:00", "18:00");
        var day = o.Today.AddDays(-4);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        var (came, _) = await o.HireAsync(manager: manager);
        var (missing, _) = await o.HireAsync(manager: manager);
        foreach (var e in new[] { came, missing })
        {
            await o.RosterAsync(e, shift, day);
        }

        await o.PunchAsync(came, (ReportOrg.At(day, "09:00"), "in"), (ReportOrg.At(day, "18:00"), "out"));
        await o.ProcessAsync(came, day, day);
        await o.ProcessAsync(missing, day, day);
        var address = $"{Attendance}/place_days?companyId={o.Company}&from={Iso(day)}&to={Iso(day)}";
        var report = await ReadAsync(o.Hr, address);
        var row = Assert.Single(Items(report));
        Web.WebAnswers.Same("report-place-days", report);
        Assert.Equal((2L, 1L, 1L, 0L), (row.GetProperty("people").GetInt64(), row.GetProperty("present").GetInt64(), row.GetProperty("absent").GetInt64(), row.GetProperty("remote").GetInt64()));
        Assert.DoesNotContain("employment", report.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(came.ToString(), report.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(1, report.GetProperty("summary").GetProperty("present").GetInt64());
        Assert.Empty(Items(await ReadAsync(managerUser, address))); // a count of everybody is never cut to a team
    }

    // ------------------------------------------------------------------ B167

    [Trait("Requirement", "FR-ADM-OPS-10")]
    [Fact]
    public async Task G35_B167_HR_plans_the_reports_HR_may_read_and_reaches_no_other_schedule()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var colleague = await _h.UserAsync(Ct, null, "hr_admin");
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        object Body(string source, params string[] columns) => new
        {
            name = "TEST " + Guid.NewGuid().ToString("N")[..8], source, format = "csv", companyId = o.Company, recipients = new[] { hr }, frequency = "daily", runTime = "08:00", timeZone = "Asia/Karachi",
            query = new { companyId = o.Company }, columns, language = "en",
        };
        foreach (var (source, column) in new[] { ("hrm.rpt_hr_movements", "employeeNo"), ("hrm.rpt_att_muster_daily", "employeeNo"), ("hrm.rpt_leave_balance_summary", "employeeNo"), ("hrm.rpt_att_place_days", "people") })
        {
            var made = await _h.PostAsync(hr, Schedules, Body(source, column), Ct);
            Assert.True(made.Status == HttpStatusCode.Created, source + " " + made.Body);
        }

        // The form's own questions are answered with this role alone: the reports to choose from, their columns and the people who may get them.
        var sources = await ReadAsync(hr, $"{Exports}/sources");
        Assert.Contains(sources.EnumerateArray(), x => x.GetProperty("code").GetString() == "hrm.rpt_leave_balance_summary");
        Assert.DoesNotContain(sources.EnumerateArray(), x => x.GetProperty("code").GetString() == "hrm.rpt_pay_register");
        Assert.NotEmpty((await ReadAsync(hr, "/api/iam/people-lookup")).EnumerateArray());

        // A report HR may not read is refused, and a schedule of it that somebody else made does not exist for HR.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(hr, Schedules, Body("hrm.rpt_pay_register", "employeeNo"), Ct)).Status);
        var branches = await _h.PostAsync(admin, Schedules, Body("org.branches", "code"), Ct); // the administrator reads branches, and so does HR
        Assert.True(branches.Status == HttpStatusCode.Created, branches.Body);
        var foreign = branches.Json.GetProperty("id").GetGuid();
        async Task<List<Guid>> SeenAsync(Guid by) => [.. (await ReadAsync(by, Schedules)).EnumerateArray().Where(s => s.GetProperty("companyId").GetGuid() == o.Company).Select(s => s.GetProperty("id").GetGuid())];
        Assert.Contains(foreign, await SeenAsync(colleague));
        await _h.ExecAsync("update itg.report_schedules set source = 'hrm.rpt_pay_register' where id = $1", Ct, foreign);
        Assert.DoesNotContain(foreign, await SeenAsync(hr));
        foreach (var answer in new[]
        {
            await _h.GetAsync(hr, $"{Schedules}/{foreign}", Ct), await _h.GetAsync(hr, $"{Schedules}/{foreign}/runs", Ct), await _h.PostAsync(hr, $"{Schedules}/{foreign}/pause", null, Ct),
            await _h.PutAsync(hr, $"{Schedules}/{foreign}", Body("hrm.rpt_hr_movements", "employeeNo"), Ct),
        })
        {
            Assert.Equal((HttpStatusCode.NotFound, "errors.report_schedule.not_found"), (answer.Status, answer.Json.GetProperty("title").GetString()));
        }

        Assert.Equal(4, (await SeenAsync(colleague)).Count); // a colleague of HR sees what HR planned
        Assert.Equal(5, (await SeenAsync(admin)).Count); // the administrator sees them all (FR-ADM-OPS-10)
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, null, "line_manager"), Schedules, Ct)).Status);
    }

    // ------------------------------------------------------------------ B171

    [Trait("Requirement", "FR-HRM-WSP-30")]
    [Trait("Requirement", "FR-HRM-TFA-54")]
    [Fact]
    public async Task G35_B171_the_role_for_the_maps_opens_no_person_and_no_position_and_nothing_while_the_company_keeps_the_maps_off()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "map"); // a customer of its own: the switch of the task map is the customer's
        await LocationRig.LicenseAsync(fx, _h.Code);
        var geo = await LocationRig.CreateAsync(_h, retentionMonths: 6, gridDecimals: 3);
        var viewer = await _h.UserAsync(Ct, null, "map_viewer");
        var company = geo.Org.Company;
        var summary = $"/api/hrm/attendance/location-map/summary?companyId={company}";
        var tasks = $"/api/hrm/task-map?companyId={company}";
        Assert.Equal("errors.hrm.location.executive_off", (await _h.GetAsync(viewer, summary, Ct)).Json.GetProperty("title").GetString());
        Assert.Equal("errors.hrm.task.map_executive_off", (await _h.GetAsync(viewer, tasks, Ct)).Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(viewer, "/api/hrm/task-map", Ct)).Status);

        // Nothing beside the two maps, switched on or off.
        async Task NothingElseAsync()
        {
            foreach (var address in new[]
            {
                "/api/hrm/employee-list", $"/api/hrm/employments/{geo.Employment}", "/api/hrm/persons", $"/api/hrm/attendance/location-map?companyId={company}", $"/api/hrm/attendance/exceptions?companyId={company}",
                $"/api/hrm/attendance/dashboard?companyId={company}", $"{Attendance}/location_sites?companyId={company}", "/api/hrm/executive/dashboard", $"/api/hrm/executive/map?companyId={company}", "/api/hrm/hr-dashboard",
                "/api/hrm/tasks", "/api/hrm/field-duty-assignments", "/api/hrm/directory", "/api/org/locations", "/api/iam/users",
            })
            {
                var answer = await _h.GetAsync(viewer, address, Ct);
                Assert.True(answer.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, address + " " + answer.Status + " " + answer.Body);
            }
        }

        await NothingElseAsync();
        await geo.SettingAsync("hrm.att.map_executive_enabled", true);
        var (asks, decides) = (await _h.UserAsync(Ct, null, "tenant_admin"), await _h.UserAsync(Ct, null, "tenant_admin"));
        var held = await _h.PutAsync(asks, "/api/cfg/settings/hrm.tfa.executive_map_enabled", new { layer = "tenant", value = true, reason = "TEST" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(decides, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { comment = "ok" }, Ct)).Status);
        await NothingElseAsync();

        // Task events of six people at one place, of two at another and of one without a place.
        var place = await _h.ScalarAsync<Guid>("select location_id from hrm.attendance_sites where id = $1", Ct, geo.Site);
        var small = Guid.CreateVersion7();
        await _h.ExecAsync("insert into org.locations select (jsonb_populate_record(l, jsonb_build_object('id', $2::uuid, 'code', 'SMALL', 'name_i18n', '{\"en\":\"Small place\"}'::jsonb))).* from org.locations l where l.id = $1", Ct, place, small);
        await SeedEventsAsync(geo, place, 6, "inside");
        await SeedEventsAsync(geo, small, 2, "outside");
        await SeedEventsAsync(geo, null, 1, "outside");
        var map = await ReadAsync(viewer, tasks);
        Assert.True(map.GetProperty("executive").GetBoolean());
        Web.WebAnswers.Same("task-map-senior", map, "mode", "result");
        var shown = Assert.Single(map.GetProperty("byPlace").EnumerateArray());
        Assert.Equal((place, 6), (shown.GetProperty("locationId").GetGuid(), shown.GetProperty("count").GetInt32()));
        Assert.True(shown.GetProperty("name").TryGetProperty("en", out _)); // the role reads no list of places: the answer names them
        Assert.Equal((6, true), (map.GetProperty("total").GetInt32(), map.GetProperty("hiddenPlaces").GetBoolean()));
        Assert.Equal("inside", Assert.Single(map.GetProperty("byResult").EnumerateArray()).GetProperty("result").GetString());
        Assert.Equal(0, map.GetProperty("byCell").GetArrayLength());
        foreach (var more in new[] { "detail=true", "result=inside", "eventKind=start", "orgUnitId=" + geo.Org.Place.OrgUnit })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(viewer, tasks + "&" + more, Ct)).Status);
        }

        Assert.Equal(6, (await ReadAsync(viewer, "/api/hrm/task-map")).GetProperty("total").GetInt32());

        // Who also reads the map of their team chooses which of the two is meant; without the role the choice opens nothing.
        await _h.AssignAsync(geo.ManagerUser, await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'map_viewer'", Ct), null, _h.Today.AddDays(-1), null, Ct);
        Assert.False((await ReadAsync(geo.ManagerUser, tasks)).GetProperty("executive").GetBoolean());
        Assert.Equal(6, (await ReadAsync(geo.ManagerUser, tasks + "&senior=true")).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, null, "hr_admin"), tasks + "&senior=true", Ct)).Status);

        var one = await geo.PunchAsync("in", LocationRig.Centre);
        Assert.True((int)one.Status < 300, one.Body);
        var sites = await ReadAsync(viewer, summary);
        Web.WebAnswers.Same("location-summary-small", sites);
        Assert.All(sites.GetProperty("bySite").EnumerateArray(), s => Assert.True(s.GetProperty("suppressed").GetBoolean() && !s.TryGetProperty("people", out _))); // one person is under the smallest group
        Assert.DoesNotContain(geo.Employment.ToString(), sites.GetRawText(), StringComparison.Ordinal);
    }

    /// <summary>Copies a judged task event for so many people of the company at a place: what the phones of a team leave behind.</summary>
    private async Task SeedEventsAsync(LocationRig geo, Guid? place, int people, string result)
    {
        var system = Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId;
        var template = await _h.ScalarAsync<Guid?>("select id from hrm.tasks where company_id = $1 limit 1", Ct, geo.Org.Company);
        if (template is null)
        {
            var type = "gap" + Guid.NewGuid().ToString("N")[..6];
            var made = await _h.PostAsync(geo.Org.Hr, "/api/hrm/task-types", new { companyId = geo.Org.Company, code = type, name = new { en = "Gate check" } }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            var draft = await _h.PostAsync(geo.ManagerUser, "/api/hrm/tasks", new { companyId = geo.Org.Company, typeCode = type, title = "Inspect the gate", dueAt = _h.Clock.UtcNow.AddDays(1) }, Ct);
            Assert.True((int)draft.Status < 300, draft.Body);
            template = draft.Json.GetProperty("id").GetGuid();
        }

        for (var i = 0; i < people; i++)
        {
            var (employment, _) = await geo.Org.HireAsync();
            var task = Guid.CreateVersion7();
            await _h.ExecAsync("insert into hrm.tasks select (jsonb_populate_record(t, jsonb_build_object('id', $2::uuid, 'task_no', $3::text, 'company_id', $4::uuid, 'location_id', $5::uuid))).* from hrm.tasks t where t.id = $1",
                Ct, template, task, "TEST-" + task.ToString("N")[20..], geo.Org.Company, (object?)place ?? DBNull.Value);
            await _h.ExecAsync("""
                insert into hrm.location_evidence (id, company_id, event_id, event_date, employment_id, captured_at, received_at, location_status, result, network_status, subject_kind, task_id, task_event_kind, grid_cell, risk_flags, created_at, created_by)
                values ($1, $2, $3, $4, $5, $6, $6, 'ok', $7, 'online', 'task_event', $8, 'start', 'cell', '{}'::jsonb, $6, $9)
                """, Ct, Guid.CreateVersion7(), geo.Org.Company, Guid.CreateVersion7(), geo.Org.Today, employment, _h.Clock.UtcNow, result, task, system);
        }
    }

    [Trait("Requirement", "FR-HRM-WSP-30")]
    [Trait("Requirement", "FR-KRN-IAM-14")]
    [Fact]
    public async Task G35_B171_giving_the_role_for_the_maps_waits_for_a_second_person_with_the_setting_off_and_when_the_giver_holds_it()
    {
        var code = await _h.ProvisionAsync("rgm", Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
            values ($1, 'iam.maker_checker.sensitive_roles', 'tenant', null, 'false'::jsonb, now(), $2, now(), $2)
            on conflict (setting_key, layer, scope_id) do update set value = excluded.value
            """, Ct, Guid.CreateVersion7(), Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        var first = await _h.UserAsync(Ct, code, "tenant_admin");
        var holder = await _h.UserAsync(Ct, code, "tenant_admin", "map_viewer");
        var person = await _h.UserAsync(Ct, code);
        var maps = await AccessHarness.RoleIdAsync(owner, "map_viewer", Ct);
        async Task<Guid> HeldAsync(string address, object body)
        {
            var answer = await _h.PostAsync(holder, address, body, Ct, code);
            Assert.True(answer.Status == HttpStatusCode.Accepted, address + " " + answer.Status + " " + answer.Body);
            return answer.Json.GetProperty("requestId").GetGuid();
        }

        var request = await HeldAsync("/api/iam/user-roles", new { userId = person, roleId = maps, companyId = (Guid?)null, reason = "Board" });
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.user_roles where user_id = $1", Ct, person));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(holder, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "checked" }, Ct, code)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(first, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "checked" }, Ct, code)).Status);
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.user_roles where user_id = $1 and approved_by = $2", Ct, person, first));
        Assert.Equal(["hrm.location_map.executive", "hrm.tasks.map_executive"], (await AccessHarness.ScalarAsync<string>(owner,
            "select string_agg(p.code, ',' order by p.code) from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where rp.role_id = $1 and p.code like 'hrm.%'", Ct, maps)).Split(','));
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner,
            "select count(*) from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where p.code in ('hrm.location_map.executive', 'hrm.tasks.map_executive') and rp.role_id <> $1", Ct, maps)); // part of no other role
    }
}
