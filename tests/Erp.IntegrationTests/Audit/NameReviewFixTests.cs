#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Audit;

/// <summary>
/// The fixes of the fresh review of R-533 (<c>docs/reviews/R-533-review.md</c>; R-601, R-600, R-605 to R-607): names are judged row by row in the HR reports, their exports
/// and search and the organisation chart, so a user's own-scope employee role never reopens what their other role masks (H1); the baseline line manager, payroll approver,
/// finance approver and auditor read the names of the people they work with even where a class rule masks or hides the personal class (H2, R-617 ruling of 2026-12-08); a
/// report page that shows a date of birth and a chart download are logged every time (M2); the duplicate queue and the duplicate refusal follow the person's field rules
/// and are logged (M3). Through the real API, the real access engine and a real PostgreSQL.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class NameReviewFixTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Exports = "/api/itg/exports";
    private static readonly (string, string, string)[] MaskedPersonal = [("hrm.persons", "class:personal", "masked"), ("hrm.person_relations", "class:personal", "masked")];
    private static readonly string[] NameFields = ["first_name", "middle_name", "last_name", "name_local"];
    private static readonly string[] FourRoles = ["line_manager", "payroll_approver", "finance_approver", "auditor"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Gives the employment's person a unique first and last name and a date of birth; returns the first name.</summary>
    private async Task<string> NameAsync(Guid employment, string prefix, DateOnly? birth = null)
    {
        var first = prefix + Guid.NewGuid().ToString("N")[..8];
        await _h.ExecAsync("update hrm.persons set first_name = $1, last_name = 'Surname', date_of_birth = $2 where id = (select person_id from hrm.employments where id = $3)", Ct, first, birth ?? new DateOnly(1990, 5, 17), employment);
        return first;
    }

    private async Task<Guid> RoleUserAsync(string[] permissions, (string, string, string)[]? fields = null, string scope = "all")
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, permissions, [("*", scope)], fields), null, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    [Fact]
    public async Task R533_review_H1_R601_a_user_holding_the_employee_role_and_a_masking_role_sees_masked_names_in_the_report_its_export_its_search_and_the_chart()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (member, _) = await o.HireAsync();
        var memberName = await NameAsync(member, "Masked");

        // The usual user: an employee (baseline role, scope own, no field rule) who also holds a role that masks the personal class of persons in the company.
        var (mine, user) = await o.HireAsync("employee");
        var myName = await NameAsync(mine, "Own");
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employments.read", "hrm.employment_assignments.read", "hrm.persons.read", "hrm.positions.read", "itg.exports.run"], [("*", "all")], MaskedPersonal), null, _h.Today.AddDays(-1), null, Ct);

        // The report: the colleague's name is masked; the user's own row keeps the name the employee role opens.
        var report = await _h.GetAsync(user, $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&limit=500", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        Assert.DoesNotContain(memberName, report.Body, StringComparison.Ordinal);
        var row = report.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("employmentId").GetString() == member.ToString());
        Assert.StartsWith("****", row.GetProperty("firstName").GetString(), StringComparison.Ordinal);
        Assert.Contains(myName, report.Body, StringComparison.Ordinal);

        // The search by name does not look at a masked name; the user's own name is found.
        Assert.Empty((await _h.GetAsync(user, $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&search={memberName}", Ct)).Json.GetProperty("items").EnumerateArray());
        Assert.Single((await _h.GetAsync(user, $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&search={myName}", Ct)).Json.GetProperty("items").EnumerateArray());

        // The export has the same rows as the screen: no colleague's name.
        var file = await ExportAsync(user, o.Company, "employee_master");
        Assert.DoesNotContain(memberName, file, StringComparison.Ordinal);
        Assert.Contains(myName, file, StringComparison.Ordinal);

        // The organisation chart (headcount model, by managers) shows the colleague's name masked and the user's own.
        var chart = await _h.GetAsync(user, $"/api/hrm/org-chart?companyId={o.Company}", Ct);
        Assert.True(chart.Status == HttpStatusCode.OK, chart.Body);
        Assert.DoesNotContain(memberName, chart.Body, StringComparison.Ordinal);
        Assert.Contains(myName, chart.Body, StringComparison.Ordinal);
        var csv = await _h.PostAsync(user, "/api/hrm/org-chart/export", new { companyId = o.Company, format = "csv" }, Ct);
        Assert.Equal(HttpStatusCode.OK, csv.Status);
        Assert.DoesNotContain(memberName, csv.Body, StringComparison.Ordinal);

        // HR (no field rule) still sees every name everywhere.
        Assert.Contains(memberName, (await _h.GetAsync(o.Hr, $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&search={memberName}", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(memberName, (await _h.GetAsync(o.Hr, $"/api/hrm/org-chart?companyId={o.Company}", Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R533_review_H2_R617_the_four_baseline_roles_read_names_and_a_line_manager_whose_personal_class_is_hidden_still_sees_the_teams_names()
    {
        // The shipped rules: the four roles read the names of hrm.persons (read only); the father's or spouse's name gets no exception (another person's name).
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        foreach (var role in FourRoles)
        {
            var preview = await _h.GetAsync(admin, $"/api/iam/roles/{await _h.RoleIdAsync(role, Ct)}/field-preview?resource=hrm.persons", Ct);
            Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
            var levels = preview.Json.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("field").GetString()!, f => f.GetProperty("access").GetString());
            foreach (var field in NameFields)
            {
                Assert.True(levels[field] == "read_only", $"{role} {field}: {levels[field]}");
            }

            var rules = await _h.ScalarAsync<long>(
                "select count(*) from iam.field_policies fp join iam.roles r on r.id = fp.role_id where r.code = $1 and fp.resource_type = 'hrm.persons' and fp.field_key = any($2) and fp.access = 'read_only'", Ct, role, NameFields);
            Assert.Equal(4L, rules);
            Assert.Equal(0L, await _h.ScalarAsync<long>(
                "select count(*) from iam.field_policies fp join iam.roles r on r.id = fp.role_id where r.code = $1 and fp.resource_type = 'hrm.persons' and fp.field_key = 'father_or_spouse_name'", Ct, role));
        }

        // The baseline line manager (with the employee role every employee holds) sees the team's names in the employee list and the HR people report.
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        await _h.AssignAsync(managerUser, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
        var (member, _) = await o.HireAsync(manager: manager);
        var memberName = await NameAsync(member, "Team");
        var list = await _h.GetAsync(managerUser, $"/api/hrm/employee-list?companyId={o.Company}&search={memberName}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.Equal(memberName, list.Json.GetProperty("items").EnumerateArray().Single().GetProperty("person").GetProperty("firstName").GetString());
        var report = await _h.GetAsync(managerUser, $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&search={memberName}", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        Assert.Equal(memberName, report.Json.GetProperty("items").EnumerateArray().Single().GetProperty("firstName").GetString());

        // Once a class rule masks the personal class and hides it on persons (R-534, PR #239), the name rules still open the names, and nothing else: a role made like the
        // line manager with those class rules and the shipped name exceptions sees the team's names and no date of birth.
        var (boss, bossUser) = await o.HireAsync();
        var (report2, _) = await o.HireAsync(manager: boss);
        var teamName = await NameAsync(report2, "Kept");
        var exceptions = NameFields.Select(f => ("hrm.persons", f, "read_only")).ToArray();
        await _h.AssignAsync(bossUser, await _h.RoleAsync(Ct, ["hrm.employments.read", "hrm.employment_assignments.read", "hrm.persons.read", "hrm.reports.hr.read"], [("*", "direct_team")],
            [("*", "class:personal", "masked"), ("*", "class:restricted", "hidden"), ("hrm.persons", "class:personal", "hidden"), .. exceptions]), null, _h.Today.AddDays(-1), null, Ct);
        var team = await _h.GetAsync(bossUser, $"/api/hrm/employee-list?companyId={o.Company}&search={teamName}", Ct);
        Assert.True(team.Status == HttpStatusCode.OK, team.Body);
        Assert.Equal(teamName, team.Json.GetProperty("items").EnumerateArray().Single().GetProperty("person").GetProperty("firstName").GetString());
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, report2);
        var record = await _h.GetAsync(bossUser, $"/api/hrm/persons/{person}", Ct);
        Assert.True(record.Status == HttpStatusCode.OK, record.Body);
        Assert.Equal(teamName, record.Json.GetProperty("firstName").GetString());
        Assert.False(record.Json.TryGetProperty("dateOfBirth", out _), record.Body);
        var teamReport = await _h.GetAsync(bossUser, $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&search={teamName}", Ct);
        Assert.Equal(teamName, teamReport.Json.GetProperty("items").EnumerateArray().Single().GetProperty("firstName").GetString());
    }

    /// <summary>The names in the attendance and the leave reports follow the same rules as in the HR reports, on the page, in the search and in the file (X3, R-3350).</summary>
    [Theory]
    [InlineData("attendance")]
    [InlineData("leave")]
    public async Task X3_R533_GHR_02_FR_HRM_ATT_19_FR_HRM_LVE_16_names_in_attendance_and_leave_reports_follow_the_persons_field_rules_and_the_access_log(string module)
    {
        var o = await ReportOrg.CreateAsync(_h);
        var day = o.Today.AddDays(-4);
        var shift = await o.ShiftAsync("09:00", "18:00");
        var (member, _) = await o.HireAsync();
        var (mine, user) = await o.HireAsync("employee");
        var (memberName, myName) = (await NameAsync(member, "Masked"), await NameAsync(mine, "Own"));
        foreach (var e in new[] { member, mine })
        {
            if (module == "attendance")
            {
                await o.RosterAsync(e, shift, day);
                await o.PunchAsync(e, (ReportOrg.At(day, "09:02"), "in"), (ReportOrg.At(day, "18:00"), "out"));
                await o.ProcessAsync(e, day, day);
            }
            else
            {
                await _h.RowAsync("hrm.leave_requests", o.Company, new Dictionary<string, object?> { ["employment_id"] = e, ["status"] = "submitted", ["from_date"] = day, ["to_date"] = day }, Ct);
            }
        }

        var (path, source, rights) = module == "attendance"
            ? ($"/api/hrm/attendance/reports/muster_daily?companyId={o.Company}&from={ReportOrg.Iso(day)}&to={ReportOrg.Iso(day)}", "hrm.rpt_att_muster_daily", new[] { "hrm.attendance_reports.read", "hrm.attendance_days.read" })
            : ($"/api/hrm/leave/reports/pending_requests?companyId={o.Company}", "hrm.rpt_leave_pending_requests", new[] { "hrm.leave_reports.read", "hrm.leave_requests.read" });
        object query = module == "attendance" ? new { companyId = o.Company, from = ReportOrg.Iso(day), to = ReportOrg.Iso(day) } : new { companyId = o.Company };
        rights = [.. rights, "hrm.employments.read", "hrm.employment_assignments.read", "hrm.persons.read", "itg.exports.run"];

        // An employee who also holds a customer's own role that masks personal details: a colleague's name is masked, their own is not, on the page and in the file; the search does not find a masked name.
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, rights, [("*", "all")], MaskedPersonal), null, _h.Today.AddDays(-1), null, Ct);
        var page = await _h.GetAsync(user, path, Ct);
        Assert.True(page.Status == HttpStatusCode.OK, page.Body);
        Assert.Contains(member.ToString(), page.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(memberName, page.Body, StringComparison.Ordinal);
        Assert.Contains(myName, page.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(member.ToString(), (await _h.GetAsync(user, $"{path}&search={memberName}", Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(mine.ToString(), (await _h.GetAsync(user, $"{path}&search={myName}", Ct)).Body, StringComparison.Ordinal);
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, member);
        Assert.Contains(member.ToString(), (await _h.GetAsync(user, $"{path}&search={number}", Ct)).Body, StringComparison.Ordinal); // found by the number as before
        var file = await ExportAsync(user, o.Company, source, query, "employeeNo", "firstName", "lastName");
        Assert.True(file.Contains(number, StringComparison.Ordinal) && file.Contains(myName, StringComparison.Ordinal) && !file.Contains(memberName, StringComparison.Ordinal), file);

        // A reader who sees names: the pages of a day are one line of the access log, each file one of its own; the file needs a reason because it holds personal details.
        var reader = await RoleUserAsync(rights);
        Assert.Contains(memberName, (await _h.GetAsync(reader, path, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains(memberName, (await _h.GetAsync(reader, $"{path}&search={memberName}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(1L, await NameListRowsAsync(reader));
        object[] columns = [new { field = "employeeNo", label = "No" }, new { field = "firstName", label = "Name" }];
        var unexplained = await _h.PostAsync(reader, Exports, new { source, query, format = "csv", companyId = o.Company, language = "en", columns }, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, "errors.export.reason_required"), (unexplained.Status, unexplained.Json.GetProperty("title").GetString()));
        Assert.Contains(memberName, await ExportAsync(reader, o.Company, source, query, "employeeNo", "firstName"), StringComparison.Ordinal);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and action = 'export' and entity_type = $2 and fields @> array['first_name']", Ct, reader, source));
        var plain = await _h.PostAsync(reader, Exports, new { source, query, format = "csv", companyId = o.Company, language = "en", columns = columns[..1] }, Ct);
        Assert.True(plain.Status == HttpStatusCode.Accepted, plain.Body); // without a name no reason is asked
    }

    [Fact]
    public async Task R533_review_M2_R600_a_report_page_with_dates_of_birth_and_an_export_are_logged_every_time_a_new_name_field_adds_one_row_and_a_chart_download_every_time()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (member, _) = await o.HireAsync();
        await NameAsync(member, "Logged");
        var report = $"/api/hrm/hr-reports/employee_master?companyId={o.Company}";

        // A reader who sees dates of birth: each page is logged, with the date of birth among the fields (M2a).
        var reader = await RoleUserAsync(["hrm.reports.hr.read", "hrm.employments.read", "hrm.persons.read", "itg.exports.run"]);
        await _h.GetAsync(reader, report, Ct);
        await _h.GetAsync(reader, report, Ct);
        Assert.Equal(2L, await _h.ScalarAsync<long>(
            "select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons' and entity_id is null and fields @> array['date_of_birth', 'first_name']", Ct, reader));

        // An export is logged every time (slice item 6, review L3).
        await ExportAsync(reader, o.Company, "employee_master");
        await ExportAsync(reader, o.Company, "employee_master");
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and action = 'export' and entity_type = 'hrm.rpt_hr_employee_master'", Ct, reader));

        // The chart on screen is a name list (one row a day); each download is logged every time, the CSV as an export (M2b).
        var charter = await RoleUserAsync(["hrm.positions.read", "hrm.employments.read", "hrm.employment_assignments.read", "hrm.persons.read"]);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(charter, $"/api/hrm/org-chart?companyId={o.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(charter, $"/api/hrm/org-chart?companyId={o.Company}", Ct)).Status);
        Assert.Equal(1L, await NameListRowsAsync(charter));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(charter, "/api/hrm/org-chart/export", new { companyId = o.Company, format = "csv" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(charter, "/api/hrm/org-chart/export", new { companyId = o.Company, format = "csv" }, Ct)).Status);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons' and action = 'export'", Ct, charter));
        Assert.Equal(1L, await NameListRowsAsync(charter));

        // A reader who sees only names: many pages are one row; a page that shows a name field not yet recorded that day adds one more row (slice item 6, review L3).
        var names = await RoleUserAsync(["hrm.reports.hr.read", "hrm.employments.read", "hrm.persons.read"], [("hrm.persons", "date_of_birth", "hidden"), ("hrm.persons", "last_name", "hidden")]);
        await _h.GetAsync(names, report, Ct);
        await _h.GetAsync(names, report, Ct);
        Assert.Equal(1L, await NameListRowsAsync(names));
        await _h.AssignAsync(names, await _h.RoleAsync(Ct, ["hrm.persons.read"], [("*", "all")], [("hrm.persons", "date_of_birth", "hidden")]), null, _h.Today.AddDays(-1), null, Ct);
        await _h.GetAsync(names, report, Ct);
        await _h.GetAsync(names, report, Ct);
        Assert.Equal(2L, await NameListRowsAsync(names));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id is null and fields @> array['first_name', 'last_name']", Ct, names));
    }

    [Fact]
    public async Task R533_review_M3_R601_the_duplicate_queue_and_the_duplicate_refusal_follow_the_persons_field_rules_and_are_logged()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var first = "Twin" + Guid.NewGuid().ToString("N")[..8];
        var birth = "1985-03-0" + Random.Shared.Next(1, 9).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var existing = await _h.PostAsync(hr, "/api/hrm/persons", new { firstName = first, lastName = "Person", gender = "male", dateOfBirth = birth }, Ct);
        Assert.True(existing.Status == HttpStatusCode.Created, existing.Body);
        var existingId = existing.Json.GetProperty("id").GetGuid();
        var reviewed = await _h.PostAsync(hr, "/api/hrm/persons", new { firstName = first, lastName = "Person", gender = "male", dateOfBirth = birth, duplicates = "review" }, Ct);
        Assert.True(reviewed.Status == HttpStatusCode.Created, reviewed.Body);
        var reviewedId = reviewed.Json.GetProperty("id").GetGuid();

        // HR sees both names in the queue; the page is logged under the name rule (a name list).
        var item = await CaseAsync(hr, reviewedId);
        Assert.StartsWith(first, item.GetProperty("person").GetProperty("name").GetString(), StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons' and entity_id is null and 'first_name' = any(fields)", Ct, hr) >= 1);

        // A role that masks the personal class of persons sees the names masked in the queue, and nothing is logged for it (such a role cannot write names, so it never
        // reaches the duplicate refusal: a masked field is not editable).
        var masked = await RoleUserAsync(["hrm.person_duplicate_cases.read", "hrm.persons.read"], MaskedPersonal);
        var maskedItem = await CaseAsync(masked, reviewedId);
        Assert.StartsWith("****", maskedItem.GetProperty("person").GetProperty("name").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(first, maskedItem.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1", Ct, masked));

        // The refusal names another person's record: logged with that person every time for a reader who sees the name.
        var before = await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2 and 'first_name' = any(fields)", Ct, hr, existingId);
        for (var i = 0; i < 2; i++)
        {
            var again = await _h.PostAsync(hr, "/api/hrm/persons", new { firstName = first, lastName = "Person", gender = "male", dateOfBirth = birth }, Ct);
            Assert.Equal(HttpStatusCode.Conflict, again.Status);
            Assert.Contains(first, again.Body, StringComparison.Ordinal);
        }

        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_id = $2 and 'first_name' = any(fields)", Ct, hr, existingId) >= before + 2);
    }

    [Fact]
    public async Task R533_review_M1_R605_GHR_05_R21_a_change_requests_values_are_kept_in_the_change_log_under_the_persons_key()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, user) = await o.HireAsync("employee");
        var value = "0300" + Random.Shared.Next(1000000, 9999999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var made = await _h.PostAsync(user, "/api/hrm/me/change-requests", new { kind = "contact", proposed = new { kind = "mobile", value, isPrimary = true } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var request = made.Json.GetProperty("id").GetGuid();
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);

        // The request's proposed value and snapshot are personal: no plain value in the stored entries, each under the person's key.
        var raw = await _h.ScalarAsync<string>("select string_agg(changes::text, ' ') from aud.change_log where entity_type = 'hrm.change_requests' and entity_id = $1", Ct, request);
        Assert.False(string.IsNullOrEmpty(raw));
        Assert.DoesNotContain(value, raw, StringComparison.Ordinal);
        Assert.Equal("subject", await _h.ScalarAsync<string>(
            "select c ->> 'key' from aud.change_log l, jsonb_array_elements(l.changes) c where l.entity_type = 'hrm.change_requests' and l.entity_id = $1 and c ->> 'field' = 'proposed' limit 1", Ct, request));
        Assert.Equal(person, await _h.ScalarAsync<Guid>("select subject_person_id from aud.change_log where entity_type = 'hrm.change_requests' and entity_id = $1 limit 1", Ct, request));
    }

    [Fact]
    public async Task R533_rereview_RL4_R605_GHR_05_a_letters_merged_values_are_kept_in_the_change_log_under_the_persons_key()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (employment, _) = await o.HireAsync("employee");
        var name = await NameAsync(employment, "Letter");
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var made = await _h.PostAsync(hr, "/api/hrm/letters", new { employmentId = employment, letterType = "experience", language = "en" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var letter = made.Json.GetProperty("id").GetGuid();
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);

        // The merged values hold the employee's name (the letter itself shows it to HR) ...
        var detail = await _h.GetAsync(hr, $"/api/hrm/letters/{letter}", Ct);
        Assert.True(detail.Status == HttpStatusCode.OK, detail.Body);
        Assert.Contains(name, detail.Json.GetProperty("data").GetRawText(), StringComparison.Ordinal);

        // ... but the change log keeps them under the person's key: no plain name in the stored entries.
        var raw = await _h.ScalarAsync<string>("select string_agg(changes::text, ' ') from aud.change_log where entity_type = 'hrm.employee_letters' and entity_id = $1", Ct, letter);
        Assert.False(string.IsNullOrEmpty(raw));
        Assert.DoesNotContain(name, raw, StringComparison.Ordinal);
        Assert.Equal("subject", await _h.ScalarAsync<string>(
            "select c ->> 'key' from aud.change_log l, jsonb_array_elements(l.changes) c where l.entity_type = 'hrm.employee_letters' and l.entity_id = $1 and c ->> 'field' = 'data' limit 1", Ct, letter));
        Assert.Equal(person, await _h.ScalarAsync<Guid>("select subject_person_id from aud.change_log where entity_type = 'hrm.employee_letters' and entity_id = $1 limit 1", Ct, letter));
    }

    /// <summary>The open duplicate case of a person, read page by page from the queue as the user sees it.</summary>
    private async Task<System.Text.Json.JsonElement> CaseAsync(Guid user, Guid person)
    {
        string? after = null;
        for (var page = 0; page < 50; page++)
        {
            var queue = await _h.GetAsync(user, "/api/hrm/duplicates?limit=200" + (after is null ? string.Empty : "&after=" + after), Ct);
            Assert.True(queue.Status == HttpStatusCode.OK, queue.Body);
            foreach (var c in queue.Json.GetProperty("items").EnumerateArray())
            {
                if (c.GetProperty("person").ValueKind == System.Text.Json.JsonValueKind.Object && c.GetProperty("person").GetProperty("id").GetGuid() == person)
                {
                    return c;
                }
            }

            if (queue.Json.GetProperty("next").ValueKind != System.Text.Json.JsonValueKind.String)
            {
                break;
            }

            after = queue.Json.GetProperty("next").GetString();
        }

        Assert.Fail("The duplicate case is not in the queue.");
        return default;
    }

    private Task<long> NameListRowsAsync(Guid user) =>
        _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons' and entity_id is null and action = 'view'", Ct, user);

    private Task<string> ExportAsync(Guid user, Guid company, string code) => ExportAsync(user, company, "hrm.rpt_hr_" + code, new { companyId = company }, "employeeNo", "firstName", "lastName", "dateOfBirth");

    private async Task<string> ExportAsync(Guid user, Guid company, string source, object query, params string[] columns)
    {
        var asked = await _h.PostAsync(user, Exports, new
        {
            source, query, format = "csv", companyId = company, language = "en", reason = "Workforce review (a personal field is in the file)",
            columns = columns.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        var view = await _h.GetAsync(user, $"{Exports}/{id}", Ct);
        Assert.Equal("done", view.Json.GetProperty("status").GetString());
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var file = await client.GetAsync(new Uri($"{Exports}/{id}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        return Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
    }
}
