#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// G26, B113 (ruled in R-3416; R-3927 to R-3930; FR-ADM-ROL-02, FR-KRN-IAM-11 to -14, FR-XM-32): an administrator who holds none of its rights has a copy of a ready-made role that opens the same or less, makes it narrower and gives it
/// to others, always with a second administrator. Every way of making it wider is refused: a right, a field, records, a company, a later change of the copy, giving it to oneself; at the request and again at the approval.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class RoleCopyTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Unheld = "errors.access.cannot_grant_unheld";
    private const string People = "hrm.persons.read";
    private const string Jobs = "hrm.employments.read";

    private AccessHarness _h = null!;
    private Guid _admin;
    private Guid _second;
    private readonly List<Guid> _readyMade = [];

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        _admin = await _h.UserAsync(Ct, null, "tenant_admin");
        _second = await _h.UserAsync(Ct, null, "tenant_admin");
    }

    /// <summary>The customer is shared with other tests, which count the shipped roles: what this test called shipped is one of the customer's own again.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_readyMade.Count > 0)
        {
            await _h.ExecAsync("update iam.roles set source = 'tenant', baseline_code = null where id = any($1)", Ct, (object)_readyMade.ToArray());
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewCode() => "c" + Guid.NewGuid().ToString("N")[..10];

    private static void Refused(Answer answer, string key = Unheld) =>
        Assert.True(answer.Status is HttpStatusCode.Forbidden or HttpStatusCode.Conflict && answer.Text("title") == key, $"{(int)answer.Status} {answer.Body}");

    private static Guid Request(Answer held)
    {
        Assert.True(held.Status == HttpStatusCode.Accepted, $"{(int)held.Status} {held.Body}");
        return held.Json.GetProperty("requestId").GetGuid();
    }

    private Task<Answer> CopyAsync(Guid by, Guid source, string? code = null) =>
        _h.PostAsync(by, "/api/iam/roles", new { code = code ?? NewCode(), name = new { en = "Our role", ur = "ہمارا کردار" }, copyFromRoleId = source, reason = "for the branch" }, Ct);

    private Task<Answer> ApproveAsync(Guid by, Answer held) => _h.PostAsync(by, $"/api/iam/maker-checker-requests/{Request(held)}/approve", new { reason = "checked" }, Ct);

    private async Task<Answer> ScopeAsync(Guid by, Guid role, string resource, string? scope) =>
        await _h.PutAsync(by, $"/api/iam/roles/{role}/data-scopes", new { scopes = new[] { new { resource, dataScopeId = scope is null ? (Guid?)null : await ScopeIdAsync(scope) } }, reason = "work" }, Ct);

    private Task<Answer> FieldAsync(Guid by, Guid role, string resource, string field, string? access) =>
        _h.PutAsync(by, $"/api/iam/roles/{role}/field-policies", new { fields = new[] { new { resource, field, access } }, reason = "work" }, Ct);

    private Task<Answer> PermissionsAsync(Guid by, Guid role, params string[] permissions) => _h.PutAsync(by, $"/api/iam/roles/{role}/permissions", new { permissions, reason = "work" }, Ct);

    private Task<Answer> GiveAsync(Guid by, Guid to, Guid role, Guid? company = null) => _h.PostAsync(by, "/api/iam/user-roles", new { userId = to, roleId = role, companyId = company, reason = "work" }, Ct);

    private Task<Guid> ScopeIdAsync(string code) => _h.ScalarAsync<Guid>("select id from iam.data_scopes where code = $1", Ct, code);

    /// <summary>A role as if it were shipped with the product: reads everybody, with personal fields read only, restricted ones hidden, salary read only. No sensitive right.</summary>
    private async Task<Guid> ReadyMadeAsync((string, object)[]? scopes = null)
    {
        var id = await _h.RoleAsync(Ct, [Jobs, People], scopes ?? [("*", "all")], [("*", "class:personal", "read_only"), ("*", "class:restricted", "hidden"), ("hrm.persons", "class:salary", "read_only")]);
        await _h.ExecAsync("update iam.roles set source = 'module', baseline_code = code where id = $1", Ct, id);
        _readyMade.Add(id);
        return id;
    }

    /// <summary>An approved copy, made by the one administrator and approved by the other.</summary>
    private async Task<Guid> ApprovedCopyAsync(Guid source)
    {
        var code = NewCode();
        var held = await CopyAsync(_admin, source, code);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.roles where code = $1", Ct, code)); // nothing exists before the second person has decided
        var done = await ApproveAsync(_second, held);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        return await _h.RoleIdAsync(code, Ct);
    }

    private async Task ApprovedAsync(Answer held)
    {
        var done = await ApproveAsync(_second, held);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
    }

    private Task<string> ContentAsync(Guid role) => _h.ScalarAsync<string>("""
        select concat_ws('|', (select string_agg(p.code, ',' order by p.code) from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where rp.role_id = $1),
            (select string_agg(resource_type || '=' || data_scope_id, ',' order by resource_type) from iam.role_data_scopes where role_id = $1),
            (select string_agg(resource_type || '.' || field_key || '=' || access, ',' order by resource_type, field_key) from iam.field_policies where role_id = $1))
        """, Ct, role);

    [Fact]
    public async Task B113_FR_ADM_ROL_02_an_administrator_copies_every_ready_made_HR_and_payroll_role_with_a_second_administrator_and_gives_it_to_somebody_else()
    {
        foreach (var name in new[] { "hr_admin", "line_manager", "payroll_officer", "payroll_manager", "recruiter", "employee" })
        {
            var source = await _h.RoleIdAsync(name, Ct);
            var copy = await ApprovedCopyAsync(source);
            Assert.Equal(await ContentAsync(source), await ContentAsync(copy));
            Assert.Equal(("tenant", name, _admin), (await _h.ScalarAsync<string>("select source from iam.roles where id = $1", Ct, copy), await _h.ScalarAsync<string>("select baseline_code from iam.roles where id = $1", Ct, copy),
                await _h.ScalarAsync<Guid>("select created_by from iam.roles where id = $1", Ct, copy)));

            var person = await _h.UserAsync(Ct);
            await ApprovedAsync(await GiveAsync(_admin, person, copy)); // sensitive, so a second person, as for the ready-made role (CR-210)
            Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from iam.user_roles where user_id = $1 and role_id = $2", Ct, person, copy));
        }

        // The event says that the maker did not hold what the copy gives.
        Assert.Equal(6L, await _h.ScalarAsync<long>("select count(*) from iam.outbox_messages m join iam.roles r on r.id = m.aggregate_id where m.event_type = 'iam.role_created' and r.created_by = $1 and m.payload ->> 'granted_unheld' = 'true'", Ct, _admin));
    }

    [Fact]
    public async Task B113_FR_KRN_IAM_14_FR_XM_32_a_copy_always_waits_also_without_a_sensitive_right_and_nobody_approves_their_own()
    {
        var source = await ReadyMadeAsync();
        var held = await CopyAsync(_admin, source);
        Refused(await ApproveAsync(_admin, held), "errors.maker_checker.own_request");

        // The second person reads what the copy will hold before they decide.
        var waiting = (await _h.GetAsync(_second, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == Request(held));
        Assert.Equal(("iam.role.copy", true), (waiting.GetProperty("kind").GetString(), waiting.GetProperty("canApprove").GetBoolean()));
        Assert.Contains(People, waiting.GetProperty("details").GetRawText(), StringComparison.Ordinal);
        WebAnswers.Same("role-copy-waiting", waiting, "kind", "label", "type");

        // Somebody who may approve changes but is no administrator and holds none of it does not decide it.
        var approver = await _h.UserAsync(Ct);
        await _h.AssignAsync(approver, await _h.RoleAsync(Ct, ["iam.maker_checker.approve"], [("*", "all")]), null, _h.Today, null, Ct);
        Refused(await ApproveAsync(approver, held));
        await ApprovedAsync(held);
    }

    [Fact]
    public async Task B113_only_an_administrator_of_all_companies_and_only_a_ready_made_role_or_a_copy_of_one()
    {
        var source = await ReadyMadeAsync();

        // The right to manage roles alone is not enough, nor is being administrator of one company while there are two.
        var manager = await _h.UserAsync(Ct);
        await _h.AssignAsync(manager, await _h.RoleAsync(Ct, ["iam.roles.manage", "iam.roles.read"], [("*", "all")]), null, _h.Today, null, Ct);
        Refused(await CopyAsync(manager, source));
        var company = await _h.DefaultCompanyAsync(Ct);
        await _h.CompanyAsync(Ct);
        var local = await _h.UserAsync(Ct);
        await _h.AssignAsync(local, await _h.RoleIdAsync("tenant_admin", Ct), company, _h.Today, null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await CopyAsync(local, source)).Status);

        // A role the customer made, or a pack brought, is copied by somebody who holds it.
        Refused(await CopyAsync(_admin, await _h.RoleAsync(Ct, [People], [("*", "all")])));
        var pack = await _h.RoleAsync(Ct, [People], [("*", "all")]);
        await _h.ExecAsync("update iam.roles set source = 'pack' where id = $1", Ct, pack);
        Refused(await CopyAsync(_admin, pack));

        // A copy of a copy is judged against the ready-made role, too.
        await ApprovedCopyAsync(await ApprovedCopyAsync(source));

        // R-3930: a copy of the protected Tenant Admin role is no ready-made copy for an administrator who no longer holds all of it.
        Assert.Equal(HttpStatusCode.Created, (await CopyAsync(_admin, await _h.RoleIdAsync("tenant_admin", Ct))).Status);
    }

    [Fact]
    public async Task B113_way_1_a_right_is_never_added_and_what_was_taken_away_does_not_come_back()
    {
        var copy = await ApprovedCopyAsync(await ReadyMadeAsync());
        Refused(await PermissionsAsync(_admin, copy, Jobs, People, "hrm.employments.create"));
        Assert.Equal(HttpStatusCode.OK, (await PermissionsAsync(_admin, copy, Jobs)).Status); // taking away needs nothing
        Refused(await PermissionsAsync(_admin, copy, Jobs, People)); // R-3928: compared with the copy as it is
        Assert.Contains(Jobs, await ContentAsync(copy), StringComparison.Ordinal);
        Assert.DoesNotContain(People, await ContentAsync(copy), StringComparison.Ordinal);
    }

    [Fact]
    public async Task B113_way_2_a_field_is_shown_less_openly_only_and_a_rule_is_no_way_round()
    {
        var copy = await ApprovedCopyAsync(await ReadyMadeAsync());
        await ApprovedAsync(await FieldAsync(_admin, copy, "*", "class:personal", "masked"));
        await ApprovedAsync(await FieldAsync(_admin, copy, "hrm.persons", "date_of_birth", "hidden"));

        // The class again, one table, one field, the rule taken away, a class nobody has a rule for, all more open than before.
        foreach (var (resource, field, access) in new (string, string, string?)[]
        {
            ("*", "class:personal", "read_only"), ("hrm.persons", "class:personal", "editable"), ("hrm.persons", "first_name", "read_only"), ("hrm.persons", "date_of_birth", null), ("hrm.persons", "date_of_birth", "masked"),
            ("*", "class:personal", null), ("*", "class:restricted", "masked"), ("hrm.employments", "class:restricted", "read_only"), ("*", "class:salary", "read_only"), ("hrm.persons", "class:salary", "editable"),
        })
        {
            Refused(await FieldAsync(_admin, copy, resource, field, access));
        }

        // The salary rule may go: without one a salary is hidden.
        await ApprovedAsync(await FieldAsync(_admin, copy, "hrm.persons", "class:salary", null));
    }

    [Fact]
    public async Task B113_way_3_records_only_become_fewer()
    {
        var copy = await ApprovedCopyAsync(await ReadyMadeAsync());
        await ApprovedAsync(await ScopeAsync(_admin, copy, "hrm.persons", "direct_team"));
        Refused(await ScopeAsync(_admin, copy, "hrm.persons", "all"));
        Refused(await ScopeAsync(_admin, copy, "hrm.persons", null)); // it would follow the role's scope for everything: all
        Refused(await ScopeAsync(_admin, copy, "hrm.persons", "own")); // not fewer: one's own record is not in the team
        await ApprovedAsync(await ScopeAsync(_admin, copy, "*", "own"));
        Refused(await ScopeAsync(_admin, copy, "*", "all"));

        // A ready-made role without any scope opens no record; its copy does not either.
        var closed = await ApprovedCopyAsync(await ReadyMadeAsync([("hrm.persons", "direct_team")]));
        Refused(await ScopeAsync(_admin, closed, "hrm.employments", "own"));
    }

    [Fact]
    public async Task B113_way_4_it_is_given_for_the_companies_the_giver_administers_only()
    {
        var copy = await ApprovedCopyAsync(await ReadyMadeAsync());
        var home = await _h.DefaultCompanyAsync(Ct);
        var other = await _h.CompanyAsync(Ct);
        var local = await _h.UserAsync(Ct);
        await _h.AssignAsync(local, await _h.RoleIdAsync("tenant_admin", Ct), home, _h.Today, null, Ct);
        var person = await _h.UserAsync(Ct);
        await _h.ExecAsync("update iam.users set default_company_id = $2 where id = $1", Ct, person, home);
        Refused(await GiveAsync(local, person, copy, other), "errors.access.company_not_covered");
        Refused(await GiveAsync(local, person, copy), "errors.access.company_not_covered");
        Assert.Equal(HttpStatusCode.Created, (await GiveAsync(local, person, copy, home)).Status);
    }

    [Fact]
    public async Task B113_way_5_a_copy_somebody_widened_later_is_not_given_nor_copied_nor_is_one_whose_ready_made_role_became_narrower()
    {
        // Widened by somebody who holds the rights, or straight in the database: no longer a narrower copy (R-3929).
        var source = await ReadyMadeAsync();
        var (byRight, byField) = (await ApprovedCopyAsync(source), await ApprovedCopyAsync(source));
        await _h.ExecAsync("insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = 'hrm.employments.create'", Ct, byRight);
        await _h.ExecAsync("update iam.field_policies set access = 'masked' where role_id = $1 and field_key = 'class:restricted'", Ct, byField);
        var byScope = await ApprovedCopyAsync(await ReadyMadeAsync([("*", "direct_team")]));
        await _h.ExecAsync("update iam.role_data_scopes set data_scope_id = $2 where role_id = $1", Ct, byScope, await ScopeIdAsync("all"));
        foreach (var wide in new[] { byRight, byField, byScope })
        {
            Refused(await GiveAsync(_admin, await _h.UserAsync(Ct), wide));
            Refused(await CopyAsync(_admin, wide));
        }

        // The ready-made role made narrower: its older copy now holds more than it, and is given by its holders only.
        var older = await ApprovedCopyAsync(source);
        var person = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Created, (await GiveAsync(_admin, person, older)).Status);
        await _h.ExecAsync("update iam.field_policies set access = 'masked' where role_id = $1 and field_key = 'class:personal'", Ct, source);
        Refused(await GiveAsync(_admin, await _h.UserAsync(Ct), older));
    }

    [Fact]
    public async Task B113_way_6_FR_XM_32_nobody_gives_a_copy_to_themselves_directly_through_a_group_or_as_the_second_person()
    {
        var copy = await ApprovedCopyAsync(await _h.RoleIdAsync("payroll_officer", Ct));
        Refused(await GiveAsync(_admin, _admin, copy));
        var forSecond = await GiveAsync(_admin, _second, copy);
        Refused(await ApproveAsync(_second, forSecond));

        var group = (await _h.PostAsync(_admin, "/api/iam/user-groups", new { code = NewCode(), name = new { en = "Payroll" } }, Ct)).Json.GetProperty("id").GetGuid();
        Assert.True((await _h.PostAsync(_admin, $"/api/iam/user-groups/{group}/members", new { userId = _admin }, Ct)).Status is HttpStatusCode.OK or HttpStatusCode.Created);
        Refused(await _h.PostAsync(_admin, $"/api/iam/user-groups/{group}/roles", new { roleId = copy, reason = "x" }, Ct));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.user_roles where user_id = any($1) and role_id = $2", Ct, new[] { _admin, _second }, copy));
    }

    [Fact]
    public async Task B113_FR_KRN_IAM_14_everything_is_asked_again_when_the_second_person_decides()
    {
        // The source changed after the copy was asked for: void, and nothing is made.
        var source = await ReadyMadeAsync();
        var held = await CopyAsync(_admin, source);
        await _h.ExecAsync("update iam.roles set row_version = row_version + 1 where id = $1", Ct, source);
        Refused(await ApproveAsync(_second, held), "errors.role.copy_source_changed");

        // The copy narrowed meanwhile: what was narrower when it was asked is wider now.
        var copy = await ApprovedCopyAsync(source);
        var masked = await FieldAsync(_admin, copy, "*", "class:personal", "masked");
        Assert.Equal(HttpStatusCode.OK, (await FieldAsync(_admin, copy, "*", "class:personal", "hidden")).Status); // hiding altogether opens nothing to anybody and applies at once, as on every role
        Refused(await ApproveAsync(_second, masked));
        Assert.Equal("hidden", await _h.ScalarAsync<string>("select access from iam.field_policies where role_id = $1 and resource_type = '*' and field_key = 'class:personal'", Ct, copy));

        // Whoever asked is no administrator any more.
        var third = await _h.UserAsync(Ct, null, "tenant_admin");
        var orphan = await CopyAsync(third, source);
        await _h.ExecAsync("delete from iam.user_roles where user_id = $1", Ct, third);
        Refused(await ApproveAsync(_second, orphan));

        // The copy was widened while giving it waited.
        var payroll = await ApprovedCopyAsync(await _h.RoleIdAsync("payroll_officer", Ct));
        var person = await _h.UserAsync(Ct);
        var given = await GiveAsync(_admin, person, payroll);
        await _h.ExecAsync("insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = 'hrm.pay.change.approve'", Ct, payroll);
        Refused(await ApproveAsync(_second, given));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.user_roles where user_id = $1", Ct, person));
    }

    [Fact]
    public async Task B113_FR_ADM_ROL_02_the_role_says_beforehand_what_the_reader_may_do_and_the_ready_made_role_itself_stays_as_it_was()
    {
        async Task<(bool Holds, string Copy, bool Narrow)> LimitsAsync(Guid user, Guid role)
        {
            var limits = (await _h.GetAsync(user, $"/api/iam/roles/{role}/summary", Ct)).Json.GetProperty("limits");
            return (limits.GetProperty("holds").GetBoolean(), limits.GetProperty("copy").GetString()!, limits.GetProperty("narrow").GetBoolean());
        }

        var hr = await _h.RoleIdAsync("hr_admin", Ct);
        Assert.Equal((false, "asks", false), await LimitsAsync(_admin, hr));
        Assert.Equal((true, "yes", false), await LimitsAsync(_admin, await _h.RoleIdAsync("company_admin", Ct)));
        Assert.Equal((false, "no", false), await LimitsAsync(_admin, await _h.RoleAsync(Ct, [People], [("*", "all")])));
        Assert.Equal((false, "asks", true), await LimitsAsync(_admin, await ApprovedCopyAsync(hr)));
        var small = await ReadyMadeAsync();
        WebAnswers.Same("role-ready-made", (await _h.GetAsync(_admin, $"/api/iam/roles/{small}/summary", Ct)).Json, "copy", "source");
        WebAnswers.Same("role-own-copy", (await _h.GetAsync(_admin, $"/api/iam/roles/{await ApprovedCopyAsync(small)}/summary", Ct)).Json, "copy", "source");

        // The ready-made role is not narrowed this way: only a copy is the administrator's own.
        Refused(await FieldAsync(_admin, hr, "hrm.persons", "date_of_birth", "hidden"));
        Refused(await ScopeAsync(_admin, hr, "hrm.persons", "direct_team"));
    }
}
