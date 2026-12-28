#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Access;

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
    [Trait("Requirement", "FR-HRM-PAY-16")]
    public async Task FR_HRM_PAY_04_PAY_16_the_payroll_roles_read_the_grades_and_the_policies_their_forms_choose_from_and_change_neither()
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
        var copy = await _h.RoleAsync(Ct, ["iam.self.manage", "itg.exports.run"], code: code);
        await AccessHarness.ExecAsync(owner, "update iam.roles set baseline_code = 'hr_admin' where id = $1", Ct, copy);
        var copyCode = await AccessHarness.ScalarAsync<string>(owner, "select code from iam.roles where id = $1", Ct, copy);

        var upgrade = await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal((long)gone.Length, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, manager, gone));
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.role_data_scopes rs join iam.data_scopes s on s.id = rs.data_scope_id where rs.role_id = $1 and rs.resource_type = 'ntf.in_app_items' and s.code = 'own'", Ct, manager));
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, officer, gone)); // the customer's own version is never changed
        Assert.Equal(2, upgrade.RolesLackingAnnounced.Count);
        Assert.Contains("payroll_officer lacks hrm.grades.read, itg.exports.run, ntf.in_app_items.read, ntf.preferences.read, org.org_units.read", upgrade.RolesLackingAnnounced);
        var note = Assert.Single(upgrade.RolesLackingAnnounced, n => n.StartsWith(copyCode + " lacks ", StringComparison.Ordinal));
        Assert.Contains("ntf.in_app_items.update", note, StringComparison.Ordinal);
        Assert.DoesNotContain("itg.exports.run", note, StringComparison.Ordinal); // it has this one

        // Added by its administrator, or switched off: no longer named.
        await AccessHarness.ExecAsync(owner, "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2)", Ct, officer, gone);
        await AccessHarness.ExecAsync(owner, "update iam.roles set is_active = false where id = $1", Ct, copy);
        Assert.Empty((await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct)).RolesLackingAnnounced);
    }
}
