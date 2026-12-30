#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// CR-210 (spec 02 BR "a user cannot grant a permission they do not hold", FR-ADM-ROL-04, FR-KRN-IAM-14, FR-XM-32): the tenant administrator gives the
/// product's standard roles to other people without holding their permissions, so a new customer can set up its HR and payroll people; every safeguard
/// of the ruling has a test. Each test has a customer of its own where the setting or the set of administrators matters.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class AdministratorRoleGrantTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Unheld = "errors.access.cannot_grant_unheld";

    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Answer> GiveAsync(Guid by, Guid to, Guid role, Guid? company = null, string? code = null) =>
        _h.PostAsync(by, "/api/iam/user-roles", new { userId = to, roleId = role, companyId = company, reason = "set-up" }, Ct, code);

    private Task<Answer> ApproveAsync(Guid by, Answer held, string? code = null) =>
        _h.PostAsync(by, $"/api/iam/maker-checker-requests/{Request(held)}/approve", new { reason = "checked" }, Ct, code);

    private static Guid Request(Answer held)
    {
        Assert.Equal(HttpStatusCode.Accepted, held.Status);
        return held.Json.GetProperty("requestId").GetGuid();
    }

    private Task<long> HeldAsync(Guid user, Guid role) =>
        _h.ScalarAsync<long>("select count(*) from iam.user_roles where user_id = $1 and role_id = $2", Ct, user, role);

    private static void Refused(Answer answer, string key = Unheld)
    {
        Assert.Equal(HttpStatusCode.Forbidden, answer.Status);
        Assert.Equal(key, answer.Text("title"));
    }

    [Fact]
    public async Task CR_210_FR_ADM_ROL_04_the_first_administrator_of_a_new_customer_sets_up_a_second_one_and_both_give_every_HR_and_payroll_role()
    {
        // A customer exactly as provisioned, maker-checker on as shipped: the first administrator is the one provisioning made.
        var code = await _h.ProvisionAsync("rga", Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        var first = await AccessHarness.ScalarAsync<Guid>(owner,
            "select u.id from iam.users u join iam.user_roles ur on ur.user_id = u.id join iam.roles r on r.id = ur.role_id where r.code = 'tenant_admin' and not u.is_system", Ct);
        await AccessHarness.ExecAsync(owner, "update iam.users set status = 'active' where id = $1", Ct, first);

        // The Tenant Admin role is sensitive too, and a lone administrator has nobody to approve: they switch the approval off (S1.06 Q6: allowed at once while
        // they are alone), appoint the second administrator and switch it on again. Everything goes through the API.
        const string Setting = "/api/iam/settings/iam.maker_checker.sensitive_roles";
        var second = await _h.UserAsync(Ct, code);
        var adminRole = await AccessHarness.RoleIdAsync(owner, "tenant_admin", Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(first, Setting, new { value = false, reason = "one administrator" }, Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Created, (await GiveAsync(first, second, adminRole, code: code)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(first, Setting, new { value = true, reason = "two administrators" }, Ct, code)).Status);

        string[] roles = ["employee", "line_manager", "hr_admin", "recruiter", "payroll_officer", "payroll_manager", "payroll_approver", "finance_approver", "auditor", "executive", "case_officer", "case_auditor", "attendance_screen"];
        foreach (var name in roles)
        {
            var person = await _h.UserAsync(Ct, code);
            var role = await AccessHarness.RoleIdAsync(owner, name, Ct);
            var given = await GiveAsync(first, person, role, code: code);
            if (given.Status == HttpStatusCode.Accepted)
            {
                Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(second, given, code)).Status);
            }
            else
            {
                Assert.True(given.Status == HttpStatusCode.Created, $"{name}: {(int)given.Status} {given.Text("title")}"); // a role holding no sensitive permission needs no second person
            }

            Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.user_roles where user_id = $1 and role_id = $2", Ct, person, role));
        }

        // The new HR administrator can work; the administrators themselves still see no employment and no pay.
        var hr = await AccessHarness.ScalarAsync<Guid>(owner, "select ur.user_id from iam.user_roles ur join iam.roles r on r.id = ur.role_id where r.code = 'hr_admin'", Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(hr, "/api/hrm/employments", Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(first, "/api/hrm/employments", Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(second, "/api/hrm/pay-results", Ct, code)).Status);
    }

    [Fact]
    public async Task CR_210_FR_XM_32_an_administrator_never_gains_the_role_themselves_as_requester_or_approver()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var checker = await _h.UserAsync(Ct, null, "tenant_admin");
        var payroll = await _h.RoleIdAsync("payroll_manager", Ct);

        Refused(await GiveAsync(admin, admin, payroll));

        // Asked by one administrator for the other: the one who gains it cannot approve, a third can.
        var forChecker = await GiveAsync(admin, checker, payroll);
        Refused(await ApproveAsync(checker, forChecker));
        Assert.Equal(0L, await HeldAsync(checker, payroll));
        var third = await _h.UserAsync(Ct, null, "tenant_admin");
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(third, forChecker)).Status);
        Assert.Equal(1L, await HeldAsync(checker, payroll));
    }

    [Fact]
    public async Task CR_210_FR_ADM_USR_06_a_group_is_no_way_round_the_rule()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var checker = await _h.UserAsync(Ct, null, "tenant_admin");
        var payroll = await _h.RoleIdAsync("payroll_officer", Ct);
        async Task<Guid> GroupAsync() => (await _h.PostAsync(admin, "/api/iam/user-groups", new { code = "g" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Payroll" } }, Ct)).Json.GetProperty("id").GetGuid();

        // A group the administrator belongs to never gets the role from them.
        var own = await GroupAsync();
        Assert.True((await _h.PostAsync(admin, $"/api/iam/user-groups/{own}/members", new { userId = admin }, Ct)).Status is HttpStatusCode.OK or HttpStatusCode.Created);
        Refused(await _h.PostAsync(admin, $"/api/iam/user-groups/{own}/roles", new { roleId = payroll, reason = "x" }, Ct));

        // Nor by joining the group after asking and before the second person decides: the approval and the approver's inbox both refuse it.
        var later = await GroupAsync();
        var asked = await _h.PostAsync(admin, $"/api/iam/user-groups/{later}/roles", new { roleId = payroll, reason = "x" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        Assert.True((await _h.PostAsync(admin, $"/api/iam/user-groups/{later}/members", new { userId = admin }, Ct)).Status is HttpStatusCode.OK or HttpStatusCode.Created);
        var inbox = await _h.GetAsync(checker, "/api/iam/maker-checker-requests/pending", Ct);
        Assert.Contains(Unheld, inbox.Json.GetProperty("toDecide").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == Request(asked)).GetRawText(), StringComparison.Ordinal);
        Refused(await ApproveAsync(checker, asked));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.user_group_roles where group_id = $1", Ct, later));

        // A group of others gets it with a second person; the administrator can then add others, never themselves.
        var group = await GroupAsync();
        var role = await _h.PostAsync(admin, $"/api/iam/user-groups/{group}/roles", new { roleId = payroll, reason = "payroll team" }, Ct);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(checker, role)).Status);
        Refused(await _h.PostAsync(admin, $"/api/iam/user-groups/{group}/members", new { userId = admin }, Ct));
        var officer = await _h.UserAsync(Ct);
        var member = await _h.PostAsync(admin, $"/api/iam/user-groups/{group}/members", new { userId = officer }, Ct);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(checker, member)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from iam.user_group_members where group_id = $1", Ct, group));
    }

    /// <summary>The copy of a standard role somebody asks for who does not hold its rights: it waits, and no role exists until a second administrator has approved it (R-3416).</summary>
    private async Task CopyWaitsAsync(Guid admin, Guid source)
    {
        var code = "c" + Guid.NewGuid().ToString("N")[..10];
        var copy = await _h.PostAsync(admin, "/api/iam/roles", new { code, name = new { en = "Copy" }, copyFromRoleId = source, reason = "x" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, copy.Status);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.roles where code = $1", Ct, code));
    }

    [Fact]
    public async Task CR_210_only_the_Tenant_Admin_role_and_only_standard_roles_have_the_exception()
    {
        var target = await _h.UserAsync(Ct);
        var hr = await _h.RoleIdAsync("hr_admin", Ct);

        // Holding Assign Roles through another role is not enough.
        var assigner = await _h.UserAsync(Ct);
        await _h.AssignAsync(assigner, await _h.RoleAsync(Ct, ["iam.roles.assign", "iam.maker_checker.approve"]), null, _h.Today, null, Ct);
        Refused(await GiveAsync(assigner, target, hr));

        // Neither can such a person approve what an administrator asked for.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var held = await GiveAsync(admin, target, hr);
        Refused(await ApproveAsync(assigner, held));

        // A role the customer made still needs its permissions held, and an administrator adds no permission they do not hold to any role,
        // nor has a copy of a standard role without a second administrator (ruled in R-3416; RoleCopyTests).
        var custom = await _h.RoleAsync(Ct, ["hrm.employments.read"]);
        Refused(await GiveAsync(admin, target, custom));
        Refused(await _h.PutAsync(admin, $"/api/iam/roles/{custom}/permissions", new { permissions = new[] { "hrm.employments.read", "hrm.persons.read" }, reason = "x" }, Ct));
        await CopyWaitsAsync(admin, hr);

        // An administrator role that has ended gives nothing.
        var former = await _h.UserAsync(Ct);
        await _h.AssignAsync(former, await _h.RoleIdAsync("tenant_admin", Ct), null, _h.Today.AddDays(-5), _h.Today.AddDays(-1), Ct);
        await _h.AssignAsync(former, await _h.RoleAsync(Ct, ["iam.roles.assign"]), null, _h.Today, null, Ct);
        Refused(await GiveAsync(former, target, hr));
    }

    [Fact]
    public async Task CR_210_ruling_A_an_administrator_of_one_company_gives_the_role_for_that_company_only()
    {
        var company = await _h.CompanyAsync(Ct);
        var hr = await _h.RoleIdAsync("hr_admin", Ct);
        var companyAdmin = await _h.UserAsync(Ct);
        await _h.AssignAsync(companyAdmin, await _h.RoleIdAsync("tenant_admin", Ct), company, _h.Today, null, Ct);
        // Assign Roles for all companies through another role does not widen the exception.
        await _h.AssignAsync(companyAdmin, await _h.RoleAsync(Ct, ["iam.roles.assign"]), null, _h.Today, null, Ct);
        var target = await _h.UserAsync(Ct);

        Refused(await GiveAsync(companyAdmin, target, hr));
        Assert.Equal(HttpStatusCode.Accepted, (await GiveAsync(companyAdmin, target, hr, company)).Status);
    }

    [Fact]
    public async Task CR_210_FR_KRN_IAM_14_a_sensitive_role_waits_for_a_second_person_even_with_the_setting_off_and_the_event_records_the_exception()
    {
        var code = await _h.ProvisionAsync("rgb", Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
            values ($1, 'iam.maker_checker.sensitive_roles', 'tenant', null, 'false'::jsonb, now(), $2, now(), $2)
            on conflict (setting_key, layer, scope_id) do update set value = excluded.value
            """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var checker = await _h.UserAsync(Ct, code, "tenant_admin");
        var target = await _h.UserAsync(Ct, code);
        var payroll = await AccessHarness.RoleIdAsync(owner, "payroll_manager", Ct);

        var held = await GiveAsync(admin, target, payroll, code: code);
        Refused(await ApproveAsync(admin, held, code), "errors.maker_checker.own_request");
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.user_roles where user_id = $1", Ct, target));

        // The approver's inbox says it can be decided, as the approval then does; the assignment names both people.
        var pending = await _h.GetAsync(checker, "/api/iam/maker-checker-requests/pending", Ct, code);
        Assert.Contains(Request(held).ToString(), pending.Json.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(Unheld, pending.Json.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(checker, held, code)).Status);
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.user_roles where user_id = $1 and created_by = $2 and approved_by = $3", Ct, target, admin, checker));
        Assert.Equal("true", await AccessHarness.ScalarAsync<string>(owner, "select payload ->> 'granted_unheld' from iam.outbox_messages where event_type = 'iam.role_assigned' and aggregate_id = $1", Ct, target));

        // A role whose permissions the administrator holds follows the customer's setting as before, and is not marked.
        var business = await GiveAsync(admin, checker, await AccessHarness.RoleIdAsync(owner, "company_admin", Ct), code: code);
        Assert.Equal(HttpStatusCode.Created, business.Status);
        Assert.Equal("false", await AccessHarness.ScalarAsync<string>(owner, "select payload ->> 'granted_unheld' from iam.outbox_messages where event_type = 'iam.role_assigned' and aggregate_id = $1", Ct, checker));
    }

    // ------------------------------------------------------------------ review of CR-210 (docs/reviews/CR-210-review.md)

    private async Task<Guid> GroupAsync(Guid by) =>
        (await _h.PostAsync(by, "/api/iam/user-groups", new { code = "g" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Group" } }, Ct)).Json.GetProperty("id").GetGuid();

    private Task<Guid> ScopeIdAsync(string code) => _h.ScalarAsync<Guid>("select id from iam.data_scopes where code = $1", Ct, code);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Review_CR_210_H1_N1_FR_XM_32_no_order_of_approvals_gives_the_requester_the_role(bool roleFirst, bool approverHoldsIt)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var checker = await _h.UserAsync(Ct, null, "tenant_admin");
        var payroll = await _h.RoleIdAsync("payroll_manager", Ct);
        if (approverHoldsIt)
        {
            await _h.AssignAsync(checker, payroll, null, _h.Today, null, Ct);
        }

        var group = await GroupAsync(admin);
        var known = await _h.PostAsync(admin, $"/api/iam/user-groups/{group}/roles", new { roleId = await _h.RoleIdAsync("tenant_admin", Ct), reason = "x" }, Ct);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(checker, known)).Status);

        // Both requests are allowed when asked: the administrator holds all the group gives, and is not yet in it.
        var join = await _h.PostAsync(admin, $"/api/iam/user-groups/{group}/members", new { userId = admin }, Ct);
        var role = await _h.PostAsync(admin, $"/api/iam/user-groups/{group}/roles", new { roleId = payroll, reason = "x" }, Ct);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(checker, roleFirst ? role : join)).Status);
        Refused(await ApproveAsync(checker, roleFirst ? join : role));

        var both = await _h.ScalarAsync<bool>("""
            select exists (select 1 from iam.user_group_members where group_id = $1 and user_id = $2) and exists (select 1 from iam.user_group_roles where group_id = $1 and role_id = $3)
            """, Ct, group, admin, payroll);
        Assert.False(both);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review_CR_210_H2_FR_KRN_IAM_12_nobody_opens_more_records_than_their_own_access_covers(bool permissionsFirst)
    {
        // An administrator who is also an employee holds the read permissions for their own records only.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin", "employee");
        var created = await _h.PostAsync(admin, "/api/iam/roles", new { code = "c" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Mine" } }, Ct);
        var role = created.Json.GetProperty("id").GetGuid();
        Task<Answer> Scope(Guid scope, string resource) => _h.PutAsync(admin, $"/api/iam/roles/{role}/data-scopes", new { scopes = new[] { new { resource, dataScopeId = scope } }, reason = "x" }, Ct);
        Task<Answer> Permissions() => _h.PutAsync(admin, $"/api/iam/roles/{role}/permissions", new { permissions = new[] { "hrm.employments.read", "hrm.persons.read" }, reason = "x" }, Ct);
        var (all, own) = (await ScopeIdAsync("all"), await ScopeIdAsync("own"));

        if (permissionsFirst)
        {
            Assert.Equal(HttpStatusCode.OK, (await Permissions()).Status);
            Refused(await Scope(all, "*"));
            Refused(await Scope(all, "hrm.employments"));
            Assert.Equal(HttpStatusCode.OK, (await Scope(own, "*")).Status); // no wider than their own
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, (await Scope(all, "*")).Status); // an empty role opens nothing
            Refused(await Permissions());
        }

        // A role somebody else made with a wide scope is not theirs to take or give either.
        var wide = await _h.RoleAsync(Ct, ["hrm.employments.read"], [("*", "all")]);
        Refused(await GiveAsync(admin, admin, wide));
        Refused(await GiveAsync(admin, await _h.UserAsync(Ct), wide));
    }

    [Fact]
    public async Task Review_CR_210_M1_ruling_A_a_role_held_for_one_company_is_not_held_for_another()
    {
        var (mine, other) = (await _h.CompanyAsync(Ct), await _h.CompanyAsync(Ct));
        var hr = await _h.RoleIdAsync("hr_admin", Ct);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await _h.AssignAsync(admin, hr, mine, _h.Today, null, Ct);
        Refused(await GiveAsync(admin, admin, hr, other));
        Refused(await GiveAsync(admin, admin, hr));

        // Nor does a role of their own making, taken while it is still empty, open the other companies (N2).
        var made = await _h.PostAsync(admin, "/api/iam/roles", new { code = "c" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Mine" } }, Ct);
        var role = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Created, (await GiveAsync(admin, admin, role)).Status);
        var wide = await _h.PutAsync(admin, $"/api/iam/roles/{role}/data-scopes", new { scopes = new[] { new { resource = "*", dataScopeId = await ScopeIdAsync("all") } }, reason = "x" }, Ct);
        Assert.Equal(HttpStatusCode.OK, wide.Status);
        Refused(await _h.PutAsync(admin, $"/api/iam/roles/{role}/permissions", new { permissions = new[] { "hrm.employments.read" }, reason = "x" }, Ct));

        // Nor may they widen a scope for permissions they hold in one company, or have a copy of a role with them at once (R-3416).
        var narrow = await _h.RoleAsync(Ct, ["hrm.employments.read"]);
        Refused(await _h.PutAsync(admin, $"/api/iam/roles/{narrow}/data-scopes", new { scopes = new[] { new { resource = "*", dataScopeId = await ScopeIdAsync("all") } }, reason = "x" }, Ct));
        await CopyWaitsAsync(admin, hr);

        // The administrator of one company joins no group that gives a role for all companies.
        var tenantAdmin = await _h.RoleIdAsync("tenant_admin", Ct);
        var full = await _h.UserAsync(Ct, null, "tenant_admin");
        var group = await GroupAsync(full);
        var given = await _h.PostAsync(full, $"/api/iam/user-groups/{group}/roles", new { roleId = tenantAdmin, reason = "x" }, Ct);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(admin, given)).Status);
        var companyAdmin = await _h.UserAsync(Ct);
        await _h.AssignAsync(companyAdmin, tenantAdmin, mine, _h.Today, null, Ct);
        Refused(await _h.PostAsync(companyAdmin, $"/api/iam/user-groups/{group}/members", new { userId = companyAdmin }, Ct), "errors.access.all_companies"); // a group is everybody's (S1.94)
        await _h.GiveAsync(companyAdmin, null, Ct, "iam.user_groups.manage"); // and with that right they still lack what the group gives
        Refused(await _h.PostAsync(companyAdmin, $"/api/iam/user-groups/{group}/members", new { userId = companyAdmin }, Ct));
    }

    [Fact]
    public async Task Review_CR_210_M2_a_pack_role_has_no_exception_and_the_group_events_record_it()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var checker = await _h.UserAsync(Ct, null, "tenant_admin");
        var target = await _h.UserAsync(Ct);
        var pack = await _h.RoleAsync(Ct, ["hrm.employments.read"]);
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(owner, "update iam.roles set source = 'pack' where id = $1", Ct, pack);
        }

        Refused(await GiveAsync(admin, target, pack));

        var group = await GroupAsync(admin);
        var role = await _h.PostAsync(admin, $"/api/iam/user-groups/{group}/roles", new { roleId = await _h.RoleIdAsync("payroll_officer", Ct), reason = "x" }, Ct);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(checker, role)).Status);
        var member = await _h.PostAsync(admin, $"/api/iam/user-groups/{group}/members", new { userId = target }, Ct);

        // The approver sees which roles the person gets by joining.
        var inbox = await _h.GetAsync(checker, "/api/iam/maker-checker-requests/pending", Ct);
        var shown = inbox.Json.GetProperty("toDecide").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == Request(member)).GetRawText();
        Assert.Contains("changes.detail.role", shown, StringComparison.Ordinal);
        Assert.Contains(await _h.ScalarAsync<string>("select name_i18n ->> 'en' from iam.roles where code = 'payroll_officer'", Ct) ?? "?", shown, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(checker, member)).Status);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from iam.outbox_messages where aggregate_id = $1 and payload ->> 'granted_unheld' = 'true'", Ct, group));
    }
}
