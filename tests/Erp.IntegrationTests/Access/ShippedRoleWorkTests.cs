#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// Part G1 of Release 1 (CR-231, R-3254, R-3261 to R-3269): the ready-made roles do the work of the pages they open, each tried ALONE, without Business User beside it, through the real API
/// pipeline, the real access engine and a real PostgreSQL. The check of every page against every role is <c>build/role-pages.mjs</c>; these are the answers it cannot see.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ShippedRoleWorkTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Everybody =
    [
        "employee", "line_manager", "hr_admin", "recruiter", "payroll_officer", "payroll_manager", "payroll_approver", "finance_approver", "executive", "auditor", "company_admin", "system_admin", "business_user", "approver", "tenant_admin",
        "case_officer", "case_auditor", // R-3258; the account of a check-in screen (R-3269) has no notices and is not here
    ];

    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _h = await AccessHarness.ForAsync(fx);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> NoticeAsync(Guid user)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into ntf.in_app_items (id, user_id, event_code, title, body, event_group, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'hrm.test', 'A notice', 'Its text', 'hrm', now(), $2, now(), $2)
            """, Ct, id, user);
        return id;
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-NTF-01")]
    [Trait("Requirement", "FR-HRM-ROL-01")]
    public async Task FR_KRN_NTF_01_HRM_ROL_01_every_shipped_role_alone_reads_and_marks_its_own_notices_and_chooses_their_emails()
    {
        var colleague = await _h.UserAsync(Ct);
        var theirs = await NoticeAsync(colleague);
        foreach (var role in Everybody)
        {
            var me = await _h.UserAsync(Ct, null, role);
            var mine = await NoticeAsync(me);
            var list = await _h.GetAsync(me, "/api/ntf/centre/items", Ct);
            Assert.True(list.Status == HttpStatusCode.OK, $"{role}: {list.Status} {list.Body}");
            Assert.Equal(mine, Assert.Single(list.Json.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            Assert.Equal(1, (await _h.GetAsync(me, "/api/ntf/centre/unread-count", Ct)).Json.GetProperty("unread").GetInt32());
            var read = await _h.PostAsync(me, $"/api/ntf/centre/items/{mine}/read", new { }, Ct);
            Assert.True((int)read.Status < 300, $"{role}: {read.Status} {read.Body}");
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(me, $"/api/ntf/centre/items/{theirs}/read", new { }, Ct)).Status);
            var preferences = await _h.GetAsync(me, "/api/ntf/centre/preferences", Ct);
            Assert.True(preferences.Status == HttpStatusCode.OK, $"{role}: {preferences.Status} {preferences.Body}");
            var saved = await _h.PutAsync(me, "/api/ntf/centre/preferences", new { preferences = Array.Empty<object>(), quietHours = preferences.Json.GetProperty("quietHours") }, Ct);
            Assert.True(saved.Status == HttpStatusCode.OK, $"{role}: {saved.Status} {saved.Body}");

            // The right is for one's own notices: the generated list shows nobody else's (the auditor and the tenant administrator oversee them, as before).
            if (role is not ("auditor" or "tenant_admin"))
            {
                var generated = await _h.GetAsync(me, "/api/ntf/in-app-items?limit=200", Ct);
                Assert.True(generated.Status == HttpStatusCode.OK, $"{role}: {generated.Status} {generated.Body}");
                Assert.Equal([mine], generated.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
            }
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ROL-01")]
    public async Task FR_HRM_ROL_01_lists_are_saved_as_files_by_the_roles_of_the_baseline_matrix_and_the_pages_find_the_organisation_they_name()
    {
        foreach (var role in Everybody)
        {
            var me = await _h.UserAsync(Ct, null, role);
            var exports = await _h.GetAsync(me, "/api/itg/exports/sources", Ct);
            var may = role is "hr_admin" or "payroll_officer" or "payroll_manager" or "auditor" or "company_admin" or "tenant_admin" or "business_user"; // spec 06a section 28.1, spec 02 section 23
            Assert.True(exports.Status == (may ? HttpStatusCode.OK : HttpStatusCode.Forbidden), $"{role}: {exports.Status} {exports.Body}");
            if (role is "executive" or "system_admin" or "case_officer" or "case_auditor")
            {
                continue; // their pages name no department
            }

            foreach (var path in new[] { "/api/org/companies", "/api/org/branches", "/api/org/locations", "/api/org/org-units" })
            {
                var answer = await _h.GetAsync(me, path + "?limit=5", Ct);
                Assert.True(answer.Status == HttpStatusCode.OK && answer.Json.GetProperty("items").GetArrayLength() > 0 == (await _h.ScalarAsync<long>($"select count(*) from org.{path[9..].Replace('-', '_')}", Ct) > 0), $"{role} {path}: {answer.Status} {answer.Body}");
            }
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-04")]
    [Trait("Requirement", "FR-HRM-PAY-08")]
    public async Task FR_HRM_PAY_04_PAY_08_the_payroll_roles_read_the_grades_and_the_policies_their_forms_choose_from_and_change_neither()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var code = "G" + Guid.NewGuid().ToString("N")[..6];
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(org.Hr, "/api/hrm/grades", new { companyId = org.Company, code, nameI18n = new { en = "Grade" }, rank = 1, defaults = new { }, isActive = true }, Ct)).Status);
        foreach (var role in new[] { "payroll_officer", "payroll_manager" })
        {
            var me = await _h.UserAsync(Ct, null, role);
            var grades = await _h.GetAsync(me, $"/api/hrm/grades?companyId={org.Company}", Ct);
            Assert.True(grades.Status == HttpStatusCode.OK && grades.Body.Contains(code, StringComparison.Ordinal), $"{role}: {grades.Status} {grades.Body}");
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(me, "/api/hrm/grades", new { companyId = org.Company, code = "X" + code, nameI18n = new { en = "Grade" }, rank = 2, defaults = new { }, isActive = true }, Ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(me, $"/api/hrm/policies?companyId={org.Company}", Ct)).Status); // a bonus batch names its bonus policy
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(me, "/api/hrm/policies", new { companyId = org.Company }, Ct)).Status);
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ONB-01")]
    [Trait("Requirement", "FR-HRM-CPL-01")]
    public async Task FR_HRM_ONB_01_CPL_01_hr_chooses_the_role_of_a_task_from_names_that_come_with_the_list_and_may_still_not_read_roles()
    {
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(hr, "/api/iam/roles", Ct)).Status);
        var active = await _h.ScalarAsync<long>("select count(*) from iam.roles where is_active and not is_deleted", Ct);
        foreach (var path in new[] { "/api/hrm/checklist-setup/templates", "/api/hrm/compliance/obligations" })
        {
            var roles = (await _h.GetAsync(hr, path, Ct)).Json.GetProperty("roles").EnumerateArray().ToList();
            Assert.Equal(active, roles.Count);
            var mine = roles.Single(r => r.GetProperty("code").GetString() == "hr_admin");
            Assert.Equal("HR Admin", mine.GetProperty("name").GetProperty("en").GetString());
            Assert.Equal(["code", "id", "name"], mine.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)); // never what a role may do
        }

        // Whoever only reads the list is offered no roles.
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.checklist_templates.read", "hrm.compliance_obligations.read"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(JsonValueKind.Null, (await _h.GetAsync(reader, "/api/hrm/checklist-setup/templates", Ct)).Json.GetProperty("roles").ValueKind);
        Assert.Equal(JsonValueKind.Null, (await _h.GetAsync(reader, "/api/hrm/compliance/obligations", Ct)).Json.GetProperty("roles").ValueKind);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ROL-01")]
    [Trait("Requirement", "FR-HRM-REC-06")]
    [Trait("Requirement", "FR-HRM-PRF-02")]
    public async Task FR_HRM_ROL_01_REC_06_PRF_02_what_else_the_page_check_found_the_own_requests_the_substitute_the_panel_the_review_cycles_and_the_leave_types()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        foreach (var role in new[] { "line_manager", "hr_admin", "recruiter", "payroll_officer", "payroll_manager", "payroll_approver", "finance_approver" })
        {
            var me = await _h.UserAsync(Ct, null, role);
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(me, "/api/wf/my-requests", Ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(me, "/api/iam/me/delegations", Ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(me, "/api/iam/people-lookup?search=acc", Ct)).Status);
        }

        var recruiter = await _h.UserAsync(Ct, null, "recruiter");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(recruiter, "/api/hrm/employee-list?search=a", Ct)).Status); // no employee record
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(recruiter, "/api/hrm/directory?search=acc", Ct)).Status);

        await _h.RowAsync("hrm.leave_types", org.Company, new Dictionary<string, object?> { ["code"] = "T" + Guid.NewGuid().ToString("N")[..6] }, Ct);
        await _h.RowAsync("hrm.review_cycles", org.Company, new Dictionary<string, object?> { ["name"] = "Cycle " + Guid.NewGuid().ToString("N")[..6] }, Ct);
        var (_, manager) = await org.HireAsync("line_manager");
        Assert.True((await _h.GetAsync(manager, $"/api/hrm/leave-types?companyId={org.Company}", Ct)).Json.GetProperty("items").GetArrayLength() > 0);
        Assert.Contains((await _h.GetAsync(manager, "/api/hrm/performance/cycles", Ct)).Json.GetProperty("items").EnumerateArray(), c => c.GetProperty("companyId").GetGuid() == org.Company);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-LON-02")]
    [Trait("Requirement", "FR-HRM-EXP-02")]
    [Trait("Requirement", "FR-HRM-CMP-02")]
    public async Task FR_HRM_LON_02_EXP_02_CMP_02_an_employee_finds_the_loan_types_and_expense_categories_and_a_manager_the_raise_rounds()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var loan = "L" + Guid.NewGuid().ToString("N")[..6];
        var category = "E" + Guid.NewGuid().ToString("N")[..6];
        await _h.RowAsync("hrm.loan_types", org.Company, new Dictionary<string, object?> { ["code"] = loan, ["is_active"] = true }, Ct);
        await _h.RowAsync("hrm.expense_categories", org.Company, new Dictionary<string, object?> { ["code"] = category, ["is_active"] = true }, Ct);
        var round = (Guid)(await _h.RowAsync("hrm.increment_cycles", org.Company, new Dictionary<string, object?> { ["name"] = "Round", ["budget_amount"] = 987_654m, ["exception_reason"] = "Beyond the plan" }, Ct))["id"]!;
        var (_, employee) = await org.HireAsync("employee");
        foreach (var (path, code) in new[] { ("/api/hrm/loan-types", loan), ("/api/hrm/expense-categories", category) })
        {
            var answer = await _h.GetAsync(employee, $"{path}?companyId={org.Company}", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK && answer.Body.Contains(code, StringComparison.Ordinal), $"{path}: {answer.Status} {answer.Body}");
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, path, new { companyId = org.Company, code = "X" + code, nameI18n = new { en = "Mine" } }, Ct)).Status);
        }

        var (_, manager) = await org.HireAsync("line_manager");
        Assert.Contains(category, (await _h.GetAsync(manager, $"/api/hrm/expense-categories?companyId={org.Company}", Ct)).Body, StringComparison.Ordinal);
        var rounds = await _h.GetAsync(manager, $"/api/hrm/comp/increment-cycles?companyId={org.Company}", Ct);
        Assert.True(rounds.Status == HttpStatusCode.OK, rounds.Body);
        var seen = Assert.Single(rounds.Json.GetProperty("cycles").EnumerateArray());
        Assert.Equal(round, seen.GetProperty("id").GetGuid());
        // The round, not its money: neither the budget nor why more was allowed, whatever address is asked (R-3608).
        var plain = await _h.GetAsync(manager, $"/api/hrm/increment-cycles?companyId={org.Company}", Ct);
        var one = await _h.GetAsync(manager, $"/api/hrm/increment-cycles/{round}", Ct);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (plain.Status, one.Status));
        Assert.Contains(round.ToString(), plain.Body, StringComparison.Ordinal);
        foreach (var answer in new[] { rounds, await _h.GetAsync(manager, $"/api/hrm/comp/increment-cycles/{round}", Ct), plain, one })
        {
            Assert.DoesNotContain("987654", Erp.IntegrationTests.Web.Answers.WithoutIds(answer.Body), StringComparison.Ordinal);
            Assert.DoesNotContain("Beyond the plan", answer.Body, StringComparison.Ordinal);
        }

        Assert.False(seen.TryGetProperty("budget", out _));
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var whole = await _h.GetAsync(hr, $"/api/hrm/comp/increment-cycles/{round}", Ct);
        Assert.Contains("987654", whole.Body, StringComparison.Ordinal);
        Assert.Contains("Beyond the plan", whole.Body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-WSP-22")]
    public async Task FR_HRM_WSP_22_hr_admin_reads_the_phones_of_the_support_page_and_holds_no_right_to_change_one()
    {
        // The page itself is tried with its licence in the browser; which request it makes for whom is compared by build/role-pages.mjs.
        const string Sql = "select count(*) from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where rp.role_id = $1 and p.code = $2";
        var hr = await _h.RoleIdAsync("hr_admin", Ct);
        Assert.Equal(1L, await _h.ScalarAsync<long>(Sql, Ct, hr, "iam.devices.read"));
        Assert.Equal(0L, await _h.ScalarAsync<long>(Sql, Ct, hr, "iam.devices.manage"));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-CPL-01")]
    public async Task FR_HRM_CPL_01_whoever_holds_the_owner_role_of_an_obligation_files_its_task_and_nobody_else_with_the_same_right_does()
    {
        const string Root = "/api/hrm/compliance";
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var made = await _h.PostAsync(hr, Root + "/obligations", new
        {
            companyId = org.Company, code = "G" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), name = new { en = "Filing" }, authority = "Test authority",
            recurrence = new { frequency = "monthly", anchorMonth = 1, dueMonthsAfter = 1, dueDay = 15 }, leadDays = new[] { 7 }, ownerRoleId = await _h.RoleIdAsync("payroll_officer", Ct),
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var obligation = made.Json.GetProperty("id").GetGuid();
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var reader = await _h.UserAsync(Ct, null, "auditor"); // reads the tasks, is not asked
        async Task<List<JsonElement>> Tasks(Guid who) => [.. (await _h.GetAsync(who, $"{Root}/tasks?obligationId={obligation}", Ct)).Json.GetProperty("items").EnumerateArray().Select(t => t.Clone())];
        var tasks = await Tasks(officer);
        Assert.True(tasks.Count >= 2);
        Assert.All(tasks, t => Assert.True(t.GetProperty("mayAct").GetBoolean()));
        Assert.All(await Tasks(reader), t => Assert.False(t.GetProperty("mayAct").GetBoolean()));

        var (first, second) = (tasks[0], tasks[1]);
        object Reason(JsonElement t) => new { reason = "Nothing to file", rowVersion = t.GetProperty("rowVersion").GetInt64() };
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(reader, $"{Root}/tasks/{first.GetProperty("id").GetGuid()}/not-applicable", Reason(first), Ct)).Status);

        // Holding the owner role for another company is not being asked here (R-3614): neither offered nor accepted, nor is the proof opened by it.
        var elsewhere = await _h.UserAsync(Ct, null, "auditor");
        await _h.AssignAsync(elsewhere, await _h.RoleIdAsync("payroll_officer", Ct), await _h.CompanyAsync(Ct), _h.Today.AddDays(-1), null, Ct);
        Assert.All(await Tasks(elsewhere), t => Assert.False(t.GetProperty("mayAct").GetBoolean()));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(elsewhere, $"{Root}/tasks/{first.GetProperty("id").GetGuid()}/not-applicable", Reason(first), Ct)).Status);
        var closed = await _h.PostAsync(officer, $"{Root}/tasks/{first.GetProperty("id").GetGuid()}/not-applicable", Reason(first), Ct);
        Assert.True(closed.Status == HttpStatusCode.OK, closed.Body);

        // The proof goes with it: whoever is asked uploads the file and files the task; the page of the other shows no way to.
        var taskId = second.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(officer, $"/api/doc/attachments?ownerType=hrm.compliance_tasks&ownerId={taskId}", Ct)).Status);
        var file = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'hrm.compliance_tasks', $3, 'proof.pdf', 'application/pdf', 100, 'x', 'test/' || $1::text, 1, true, 'clean', now(), $4, now(), $4, 1)
            """, Ct, file, org.Company, taskId, officer);
        var filed = await _h.PostAsync(officer, $"{Root}/tasks/{taskId}/file", new { fileId = file, rowVersion = second.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(filed.Status == HttpStatusCode.OK, filed.Body);
        Assert.False(filed.Json.GetProperty("mayAct").GetBoolean()); // a closed task is closed for everybody
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-REC-01")]
    [Trait("Requirement", "FR-HRM-REC-04")]
    [Trait("Requirement", "FR-HRM-REC-06")]
    public async Task FR_HRM_REC_01_REC_04_REC_06_a_recruiter_alone_finds_the_colleagues_and_reads_the_answers_and_a_hiring_manager_the_postings_of_their_own_request()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var recruiter = await _h.UserAsync(Ct, null, "recruiter");
        var (employment, manager) = await org.HireAsync("line_manager");
        var (_, other) = await org.HireAsync("line_manager");
        var no = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment);
        var found = await _h.GetAsync(recruiter, $"/api/hrm/recruitment/people?companyId={org.Company}&search={Uri.EscapeDataString(no)}", Ct);
        Assert.True(found.Status == HttpStatusCode.OK, found.Body);
        var person = Assert.Single(found.Json.GetProperty("items").EnumerateArray());
        Assert.Equal(employment, person.GetProperty("employmentId").GetGuid());
        Assert.Equal(["employeeNo", "employmentId", "name"], person.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)); // enough to choose, nothing of the record
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons'", Ct, recruiter) > 0);
        Assert.Equal(0, (await _h.GetAsync(recruiter, $"/api/hrm/recruitment/people?companyId={org.Company}&search=a", Ct)).Json.GetProperty("items").GetArrayLength()); // one letter lists nobody
        var elsewhere = await _h.UserAsync(Ct);
        await _h.AssignAsync(elsewhere, await _h.RoleIdAsync("recruiter", Ct), await _h.CompanyAsync(Ct), _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(elsewhere, $"/api/hrm/recruitment/people?companyId={org.Company}&search={Uri.EscapeDataString(no)}", Ct)).Status); // another company's recruiter

        // A line manager asks for people too, but only for their own requisitions: that is no right to the names of the whole company (R-3609). They pick from the employees they may see.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(manager, $"/api/hrm/recruitment/people?companyId={org.Company}&search={Uri.EscapeDataString(no)}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(await _h.UserAsync(Ct, null, "hr_admin"), $"/api/hrm/recruitment/people?companyId={org.Company}&search={Uri.EscapeDataString(no)}", Ct)).Status);

        // A candidate's answers were hidden from everybody: no role held the right they are judged by.
        await using var c = await _h.OwnerAsync(ct: Ct);
        var posting = await Recruitment.CareersSupport.PostingAsync(c, org.Company, Ct, title: "Clerk " + Guid.NewGuid().ToString("N")[..6]);
        var candidate = (Guid)(await _h.RowAsync("hrm.candidates", Guid.Empty, null, Ct))["id"]!;
        var application = (Guid)(await _h.RowAsync("hrm.applications", org.Company, new Dictionary<string, object?> { ["posting_id"] = posting.Posting, ["candidate_id"] = candidate, ["status"] = "active" }, Ct))["id"]!;
        await _h.ExecAsync("""
            insert into hrm.application_answers (id, application_id, candidate_id, question_id, value, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, '"within a month"'::jsonb, now(), $5, now(), $5, 1)
            """, Ct, Guid.CreateVersion7(), application, candidate, posting.Question, recruiter);
        foreach (var role in new[] { "recruiter", "hr_admin" })
        {
            var one = await _h.GetAsync(await _h.UserAsync(Ct, null, role), $"/api/hrm/recruitment/applications/{application}", Ct);
            Assert.True(one.Status == HttpStatusCode.OK, $"{role}: {one.Body}");
            Assert.Equal("within a month", Assert.Single(one.Json.GetProperty("answers").EnumerateArray()).GetProperty("value").GetString());
        }

        // The hiring manager reads the postings of the own request, nobody else's.
        await _h.ExecAsync("alter table hrm.requisitions disable trigger user; update hrm.requisitions set hiring_manager_employment_id = '" + employment + "' where id = '" + posting.Requisition + "'; alter table hrm.requisitions enable trigger user", Ct);
        Assert.Contains(posting.Title, (await _h.GetAsync(manager, $"/api/hrm/recruitment/postings?companyId={org.Company}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(manager, $"/api/hrm/recruitment/postings/{posting.Posting}", Ct)).Status);
        Assert.DoesNotContain(posting.Title, (await _h.GetAsync(other, $"/api/hrm/recruitment/postings?companyId={org.Company}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(other, $"/api/hrm/recruitment/postings/{posting.Posting}", Ct)).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-ROL-01")]
    [Trait("Requirement", "FR-ADM-ROL-03")]
    public async Task FR_HRM_ROL_01_ADM_ROL_03_an_upgrade_gives_the_missing_rights_to_untouched_roles_and_names_the_edited_and_copied_ones_that_lack_them()
    {
        var code = await _h.ProvisionAsync("g1r", Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        var folders = fx.Migrations.AccessFolders(["hrm"]);
        string[] gone = ["ntf.in_app_items.read", "ntf.preferences.read", "itg.exports.run", "hrm.grades.read", "org.org_units.read"];
        const string Held = "select count(*) from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where rp.role_id = $1 and p.code = any($2)";
        const string Take = "delete from iam.role_permissions rp using iam.permissions p where p.id = rp.permission_id and rp.role_id = $1 and p.code = any($2)";

        // A customer made before: the shipped roles lack the rights; one of them was edited, and one was copied.
        var (manager, officer) = (await _h.RoleIdAsync("payroll_manager", Ct, code), await _h.RoleIdAsync("payroll_officer", Ct, code));
        await AccessHarness.ExecAsync(owner, Take, Ct, manager, gone);
        await AccessHarness.ExecAsync(owner, "delete from iam.role_data_scopes where role_id = $1 and resource_type like 'ntf.%'", Ct, manager);
        await AccessHarness.ExecAsync(owner, Take, Ct, officer, gone);
        await AccessHarness.ExecAsync(owner, "update iam.roles set updated_by = $2 where id = $1", Ct, officer, await _h.UserAsync(Ct, code, "tenant_admin"));
        await AccessHarness.ExecAsync(owner, "delete from iam.field_policies where role_id = $1 and resource_type = 'hrm.pay_inputs'", Ct, officer);
        // One lacks only the reach that came with the rights: the list it opens would say that there is nothing (R-3615).
        var employee = await _h.RoleIdAsync("employee", Ct, code);
        await AccessHarness.ExecAsync(owner, "delete from iam.role_data_scopes where role_id = $1 and resource_type in ('hrm.loan_types', 'hrm.expense_categories')", Ct, employee);
        await AccessHarness.ExecAsync(owner, "update iam.role_data_scopes set data_scope_id = (select id from iam.data_scopes where code = 'all') where role_id = $1 and resource_type = 'ntf.preferences'", Ct, employee);
        await AccessHarness.ExecAsync(owner, "update iam.roles set updated_by = $2 where id = $1", Ct, employee, await _h.UserAsync(Ct, code, "tenant_admin"));
        var copy = await _h.RoleAsync(Ct, ["iam.self.manage", "itg.exports.run"], code: code);
        await AccessHarness.ExecAsync(owner, "update iam.roles set baseline_code = 'hr_admin' where id = $1", Ct, copy);
        var copyCode = await AccessHarness.ScalarAsync<string>(owner, "select code from iam.roles where id = $1", Ct, copy);

        var upgrade = await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal((long)gone.Length, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, manager, gone));
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.role_data_scopes rs join iam.data_scopes s on s.id = rs.data_scope_id where rs.role_id = $1 and rs.resource_type = 'ntf.in_app_items' and s.code = 'own'", Ct, manager));
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, officer, gone)); // the customer's own version is never changed
        Assert.Equal(3, upgrade.RolesLackingAnnounced.Count);
        Assert.Contains("payroll_officer lacks hrm.grades.read, itg.exports.run, ntf.in_app_items.read, ntf.preferences.read, org.org_units.read, the field rule class:salary = editable on hrm.pay_inputs", upgrade.RolesLackingAnnounced);
        Assert.Contains("employee lacks the reach \"all\" on hrm.expense_categories, the reach \"all\" on hrm.loan_types", upgrade.RolesLackingAnnounced); // nothing else: a reach of its own is the customer's
        var note = Assert.Single(upgrade.RolesLackingAnnounced, n => n.StartsWith(copyCode + " lacks ", StringComparison.Ordinal));
        Assert.Contains("ntf.in_app_items.update", note, StringComparison.Ordinal);
        Assert.DoesNotContain("itg.exports.run", note, StringComparison.Ordinal); // it has this one

        // Added by its administrator, or switched off: no longer named.
        await AccessHarness.ExecAsync(owner, "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2)", Ct, officer, gone);
        await AccessHarness.ExecAsync(owner, "update iam.roles set is_active = false where id = any($1)", Ct, new[] { copy, employee });
        var after = await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal("payroll_officer lacks the field rule class:salary = editable on hrm.pay_inputs", Assert.Single(after.RolesLackingAnnounced));
        await AccessHarness.ExecAsync(owner, "insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), $1, 'hrm.pay_inputs', 'class:salary', 'hidden', now(), $1, now(), $1)", Ct, officer);
        Assert.Empty((await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct)).RolesLackingAnnounced); // hidden on purpose: the customer's own rule
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-ROL-03")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task R_3611_FR_ADM_ROL_03_an_upgrade_names_the_companies_where_what_the_payroll_officer_now_enters_needs_no_second_person()
    {
        var code = await _h.ProvisionAsync("g1s", Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        var folders = fx.Migrations.AccessFolders(["hrm"]);
        async Task<IReadOnlyList<string>> OffAsync() => (await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct)).SwitchesOff;
        Task SetAsync(string layer, Guid? scope, string value) => AccessHarness.ExecAsync(owner, """
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'hrm.pay.change_approval', $1, $2, $3::text::jsonb, now(), $4, now(), $4)
            on conflict (setting_key, layer, scope_id) do update set value = excluded.value
            """, Ct, layer, scope, value, BaselineSeed.SystemUserId);
        Assert.Empty(await OffAsync()); // on, as shipped

        var company = await AccessHarness.ScalarAsync<Guid>(owner, "select id from org.companies where not is_deleted order by created_at limit 1", Ct);
        var name = await AccessHarness.ScalarAsync<string>(owner, "select code from org.companies where id = $1", Ct, company);
        await SetAsync("company", company, "false");
        Assert.StartsWith($"hrm.pay.change_approval is off for company {name}: the payroll officer role now enters", Assert.Single(await OffAsync()), StringComparison.Ordinal);
        await SetAsync("tenant", null, "false");
        await SetAsync("company", company, "true");
        Assert.DoesNotContain(await OffAsync(), l => l.Contains($"company {name}:", StringComparison.Ordinal)); // the company's own value counts first
        await AccessHarness.ExecAsync(owner, "delete from cfg.setting_values where setting_key = 'hrm.pay.change_approval' and layer = 'company'", Ct);
        Assert.Contains(name, Assert.Single(await OffAsync()), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-OPS-10")]
    [Trait("Requirement", "FR-KRN-INT-06")]
    public async Task X3_R_3902_GHR_02_an_upgrade_names_the_schedules_and_file_exchanges_that_send_names_of_people()
    {
        // Every report of attendance and leave whose rows name people is on the shipped list, and nothing else.
        var file = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fx.Migrations.AccessFolders(["hrm"]).Last(f => f.Contains("Erp.Hrm", StringComparison.Ordinal)), "baseline-roles.json"), Ct)).RootElement.GetProperty("announced_columns")[0];
        var nameless = new[] { "device_sync", "location_sites", "location_weeks", "place_days" };
        Assert.Equal(
            Erp.Hrm.Contracts.Attendance.AttendanceReportCodes.All.Except(nameless).Select(Erp.Hrm.Contracts.Attendance.AttendanceReportCodes.ExportType)
                .Concat(Erp.Hrm.Contracts.Leave.LeaveReportCodes.All.Select(Erp.Hrm.Contracts.Leave.LeaveReportCodes.ExportType)).Append("hrm.cpl_register.muster_roll").Order(StringComparer.Ordinal),
            file.GetProperty("lists").EnumerateArray().Select(l => l.GetString()!).Order(StringComparer.Ordinal));

        var company = await _h.ScalarAsync<Guid>("select id from org.companies where not is_deleted order by created_at limit 1", Ct);
        var mark = Guid.NewGuid().ToString("N")[..8];
        async Task ScheduleAsync(string name, string source, string status, params string[] columns) => await _h.RowAsync("itg.report_schedules", company, new Dictionary<string, object?>
        {
            ["name"] = $"{name} {mark}", ["source"] = source, ["status"] = status, ["definition"] = System.Text.Json.JsonSerializer.Serialize(new { query = new { }, columns }),
        }, Ct);
        await ScheduleAsync("Daily roll", "hrm.rpt_att_muster_daily", "active", "employeeNo", "firstName");
        await ScheduleAsync("Numbers only", "hrm.rpt_att_muster_daily", "active", "employeeNo");
        await ScheduleAsync("Stopped", "hrm.rpt_att_muster_daily", "paused", "firstName");
        await ScheduleAsync("Another list", "hrm.rpt_att_device_sync", "active", "firstName");
        await using var owner = await _h.OwnerAsync(_h.Code, Ct);
        var named = (await AccessSetup.EnsureAsync(owner, null, fx.Migrations.AccessFolders(["hrm"]), _h.Clock.UtcNow, Ct)).SendingNames.Where(l => l.Contains(mark, StringComparison.Ordinal));
        Assert.Equal([$"report schedule \"Daily roll {mark}\" (hrm.rpt_att_muster_daily)"], named);
    }
}
