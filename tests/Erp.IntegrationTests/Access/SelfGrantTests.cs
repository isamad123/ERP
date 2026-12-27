#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// S1.84b (R-2140, R-2290 to R-2293; spec 02 BR "a user cannot grant a permission they do not hold", FR-KRN-IAM-12, FR-KRN-IAM-13, FR-ADM-ROL-03, FR-XM-32): nobody opens masked or
/// hidden fields for themselves. Field rules are compared like permissions, by company and records, when a role is made, changed, given or taken, and a held change of a role
/// is judged for the person who asked once more at the approval. The administrator exception of CR-210 is as ruled (<see cref="AdministratorRoleGrantTests"/> runs unchanged).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SelfGrantTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Unheld = "errors.access.cannot_grant_unheld";
    private const string People = "hrm.persons.read";
    private const string Jobs = "hrm.employments.read";
    private static readonly string[] Read = [Jobs, People];
    private static readonly (string, object)[] Everybody = [("*", "all")];
    private static readonly (string, string, string)[] Masked = [("hrm.persons", "class:personal", "masked"), ("hrm.employments", "class:personal", "masked")];

    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Refused(Answer answer)
    {
        Assert.Equal(HttpStatusCode.Forbidden, answer.Status);
        Assert.Equal(Unheld, answer.Text("title"));
    }

    private static void Done(Answer answer) => Assert.True(answer.Status is HttpStatusCode.OK or HttpStatusCode.Created, $"{(int)answer.Status} {answer.Text("title")}");

    private Task<Answer> GiveAsync(Guid by, Guid to, Guid role, Guid? company = null) =>
        _h.PostAsync(by, "/api/iam/user-roles", new { userId = to, roleId = role, companyId = company, reason = "work" }, Ct);

    private Task<Answer> FieldAsync(Guid by, Guid role, string resource, string field, string? access) =>
        _h.PutAsync(by, $"/api/iam/roles/{role}/field-policies", new { fields = new[] { new { resource, field, access } }, reason = "work" }, Ct);

    private Task<Answer> PermissionsAsync(Guid by, Guid role, params string[] permissions) =>
        _h.PutAsync(by, $"/api/iam/roles/{role}/permissions", new { permissions, reason = "work" }, Ct);

    private async Task<Answer> ScopeAsync(Guid by, Guid role, string resource, string scope) =>
        await _h.PutAsync(by, $"/api/iam/roles/{role}/data-scopes", new { scopes = new[] { new { resource, dataScopeId = await _h.ScalarAsync<Guid>("select id from iam.data_scopes where code = $1", Ct, scope) } }, reason = "work" }, Ct);

    private Task<Answer> MakeAsync(Guid by, Guid? copyFrom = null) =>
        _h.PostAsync(by, "/api/iam/roles", new { code = "c" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Mine" }, copyFromRoleId = copyFrom }, Ct);

    /// <summary>An administrator who also reads everybody with personal fields masked.</summary>
    private async Task<(Guid Admin, Guid Role)> MaskedAdminAsync(params string[] more)
    {
        var admin = await _h.UserAsync(Ct, null, ["tenant_admin", .. more]);
        var role = await _h.RoleAsync(Ct, Read, Everybody, Masked);
        await _h.AssignAsync(admin, role, null, _h.Today, null, Ct);
        return (admin, role);
    }

    [Fact]
    public async Task FR_KRN_IAM_13_R2290_an_administrator_whose_role_masks_personal_fields_makes_and_takes_no_role_that_shows_them()
    {
        var (admin, masked) = await MaskedAdminAsync();

        // A twin with the same permissions and no masking, built in any order.
        var twin = (await MakeAsync(admin)).Json.GetProperty("id").GetGuid();
        Refused(await PermissionsAsync(admin, twin, Read));
        Done(await ScopeAsync(admin, twin, "*", "all"));
        Refused(await PermissionsAsync(admin, twin, Read));

        // With the masks in place first it is theirs to make, and to take: it shows nothing they do not see. Opening it afterwards is not.
        foreach (var (resource, field, access) in Masked)
        {
            Done(await FieldAsync(admin, twin, resource, field, access));
        }

        Done(await PermissionsAsync(admin, twin, Read));
        Done(await GiveAsync(admin, admin, twin));
        Refused(await FieldAsync(admin, twin, "hrm.persons", "class:personal", "read_only"));
        Refused(await FieldAsync(admin, twin, "hrm.persons", "class:personal", null));
        Refused(await FieldAsync(admin, twin, "hrm.persons", "date_of_birth", "read_only"));
        Done(await FieldAsync(admin, twin, "hrm.persons", "class:personal", "hidden"));

        // A role somebody else made without the masks is not theirs to take or give; a copy of their own role is, a copy of the open one is not.
        var open = await _h.RoleAsync(Ct, Read, Everybody);
        Refused(await GiveAsync(admin, admin, open));
        Refused(await GiveAsync(admin, await _h.UserAsync(Ct), open));
        Refused(await MakeAsync(admin, open));
        Done(await MakeAsync(admin, masked));

        // Nor through a group.
        var group = (await _h.PostAsync(admin, "/api/iam/user-groups", new { code = "g" + Guid.NewGuid().ToString("N")[..10], name = new { en = "Readers" } }, Ct)).Json.GetProperty("id").GetGuid();
        Refused(await _h.PostAsync(admin, $"/api/iam/user-groups/{group}/roles", new { roleId = open, reason = "x" }, Ct));
    }

    [Fact]
    public async Task FR_KRN_IAM_12_R2290_what_an_administrator_sees_of_their_own_record_opens_nobody_elses()
    {
        // As an employee they see the personal fields of their own record (R-2140 (2)).
        var (admin, masked) = await MaskedAdminAsync("employee");
        Refused(await FieldAsync(admin, masked, "hrm.persons", "class:personal", "read_only"));
        Refused(await FieldAsync(admin, masked, "hrm.persons", "date_of_birth", "editable"));

        // A role over one's own record only may show them; widening it to everybody may not.
        var own = await _h.RoleAsync(Ct, [People], [("*", "own")], [("hrm.persons", "class:personal", "masked")]);
        Done(await FieldAsync(admin, own, "hrm.persons", "class:personal", "read_only"));
        Refused(await ScopeAsync(admin, own, "hrm.persons", "all"));
        Refused(await ScopeAsync(admin, own, "*", "all"));
    }

    [Fact]
    public async Task FR_ADM_ROL_03_R2290_fields_seen_in_one_company_are_given_for_that_company_only()
    {
        var (admin, masked) = await MaskedAdminAsync();
        var (mine, other) = (await _h.CompanyAsync(Ct), await _h.CompanyAsync(Ct));
        var open = await _h.RoleAsync(Ct, Read, Everybody);
        await _h.AssignAsync(admin, open, mine, _h.Today, null, Ct);

        var person = await _h.UserAsync(Ct);
        Done(await GiveAsync(admin, person, open, mine));
        Refused(await GiveAsync(admin, person, open, other));
        Refused(await GiveAsync(admin, person, open));
        Refused(await FieldAsync(admin, masked, "hrm.persons", "class:personal", "read_only")); // a role belongs to the whole customer
    }

    [Fact]
    public async Task FR_KRN_MET_02_R2290_a_rule_for_one_custom_field_is_compared_too()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await _h.AssignAsync(admin, await _h.RoleAsync(Ct, [People], Everybody, [("hrm.persons", "custom.blood_group", "hidden")]), null, _h.Today, null, Ct);
        var open = await _h.RoleAsync(Ct, [People], Everybody);
        Refused(await GiveAsync(admin, admin, open));
        Done(await FieldAsync(admin, open, "hrm.persons", "custom.blood_group", "hidden"));
        Done(await GiveAsync(admin, admin, open));
        Refused(await FieldAsync(admin, open, "hrm.persons", "custom.blood_group", null));
    }

    [Fact]
    public async Task FR_KRN_DOC_01_R2291_the_files_of_a_record_are_compared_like_its_fields()
    {
        // No column of a checklist has a class; its files do (R-2280), and only the file rule asks for it.
        const string Checklists = "hrm.checklists.read";
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await _h.AssignAsync(admin, await _h.RoleAsync(Ct, [Checklists], Everybody, [("*", "class:personal", "masked")]), null, _h.Today, null, Ct);
        var open = await _h.RoleAsync(Ct, [Checklists], Everybody);
        Refused(await GiveAsync(admin, admin, open));
        var closed = await _h.RoleAsync(Ct, [Checklists], Everybody, [("hrm.checklists", "class:personal", "masked")]);
        Refused(await FieldAsync(admin, closed, "hrm.checklists", "class:personal", "read_only"));
        Done(await GiveAsync(admin, admin, closed));
    }

    [Fact]
    public async Task FR_KRN_IAM_13_CR_199_R2291_the_position_of_a_work_time_trail_is_compared_and_the_console_shows_it()
    {
        // The permission's own resource, no table (re-check S1.84 N2).
        const string Trails = "hrm.trails.read_person";
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        await _h.AssignAsync(admin, await _h.RoleAsync(Ct, [Trails], Everybody, [("*", "class:restricted", "hidden")]), null, _h.Today, null, Ct);
        Refused(await GiveAsync(admin, admin, await _h.RoleAsync(Ct, [Trails], Everybody)));
        var closed = await _h.RoleAsync(Ct, [Trails], Everybody, [("hrm.trails", "position", "hidden")]);
        Refused(await FieldAsync(admin, closed, "hrm.trails", "position", "read_only"));
        // Somebody else who holds what the role gives, so there is a second person to wait for (S1.94, R-2980).
        await _h.AssignAsync(await _h.UserAsync(Ct, null, "tenant_admin"), await _h.RoleAsync(Ct, [Trails], Everybody), null, _h.Today, null, Ct);
        Assert.Equal(HttpStatusCode.Accepted, (await GiveAsync(admin, admin, closed)).Status); // a sensitive permission: not refused, it waits for a second person
        var shown = await _h.GetAsync(admin, $"/api/iam/roles/{closed}/field-preview?resource=hrm.trails", Ct);
        Assert.True(shown.Status == HttpStatusCode.OK, shown.Body);
        Assert.Equal("position", Assert.Single(shown.Json.GetProperty("fields").EnumerateArray()).GetProperty("field").GetString());
    }

    [Theory]
    [InlineData("permissions")]
    [InlineData("scope")]
    [InlineData("fields")]
    public async Task FR_KRN_IAM_14_FR_XM_32_R2292_a_held_change_of_a_role_is_judged_again_for_the_person_who_asked(string kind)
    {
        // A role with a sensitive permission: its changes wait for a second person.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var checker = await _h.UserAsync(Ct, null, "tenant_admin");
        string[] held = [People, "hrm.benefit_claims.read"];
        var wide = await _h.RoleAsync(Ct, held, Everybody);
        var assignment = await _h.AssignAsync(admin, wide, null, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(checker, wide, null, _h.Today.AddDays(-1), null, Ct);
        var role = await _h.RoleAsync(Ct, kind == "permissions" ? ["hrm.benefit_claims.read"] : held, kind == "scope" ? null : Everybody, kind == "fields" ? [("hrm.persons", "class:personal", "masked")] : null);
        Task<Answer> Ask() => kind switch
        {
            "permissions" => PermissionsAsync(admin, role, held),
            "scope" => ScopeAsync(admin, role, "*", "all"),
            _ => FieldAsync(admin, role, "hrm.persons", "class:personal", "read_only"),
        };

        var first = await Ask();
        Assert.Equal(HttpStatusCode.Accepted, first.Status);
        var request = first.Json.GetProperty("requestId").GetGuid();

        // Their own access ends, or is masked, before the decision: refused, and the approver's inbox says so.
        await _h.ExecAsync("update iam.user_roles set valid_to = $2 where id = $1", Ct, assignment, _h.Today);
        await _h.AssignAsync(admin, await _h.RoleAsync(Ct, held, Everybody, [("*", "class:personal", "masked"), ("*", "class:restricted", "hidden")]), null, _h.Today, null, Ct);
        var inbox = await _h.GetAsync(checker, "/api/iam/maker-checker-requests/pending", Ct);
        Assert.Contains(Unheld, inbox.Json.GetProperty("toDecide").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == request).GetRawText(), StringComparison.Ordinal);
        Refused(await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "checked" }, Ct));

        // With their access back the same request goes through.
        await _h.ExecAsync("update iam.user_roles set valid_to = null where id = $1", Ct, assignment);
        Done(await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "checked" }, Ct));
    }

    [Fact]
    public async Task CR_210_R2293_the_exception_and_the_everyday_work_of_an_administrator_stay()
    {
        // The exception: a standard role to somebody else, whatever the administrator's own masks say; never to themselves.
        var (admin, _) = await MaskedAdminAsync();
        var hr = await _h.RoleIdAsync("hr_admin", Ct);
        Assert.Equal(HttpStatusCode.Accepted, (await GiveAsync(admin, await _h.UserAsync(Ct), hr)).Status);
        Refused(await GiveAsync(admin, admin, hr));

        // An administrator who is also HR administrator and payroll manager copies every shipped role and gives files back to a changed one, as the release notes say.
        // Line manager too: only that role holds hrm.trails.read_team (R-1949), so nobody else ever copied it (CR-210).
        string[] everything = ["tenant_admin", "hr_admin", "payroll_manager", "employee", "line_manager"];
        var full = await _h.UserAsync(Ct, null, everything);
        await _h.UserAsync(Ct, null, everything); // the second person, who holds what the roles give (S1.94, R-2980)
        foreach (var code in new[] { "line_manager", "payroll_approver", "finance_approver", "payroll_officer", "hr_admin", "recruiter", "employee" })
        {
            var copy = await MakeAsync(full, await _h.RoleIdAsync(code, Ct));
            Assert.True(copy.Status == HttpStatusCode.Created, $"{code}: {(int)copy.Status} {copy.Text("title")}");
        }

        var manager = (await MakeAsync(full, await _h.RoleIdAsync("line_manager", Ct))).Json.GetProperty("id").GetGuid();
        foreach (var (resource, field) in new[] { ("hrm.leave_requests", "file_ids"), ("hrm.checklists", "class:personal"), ("hrm.increment_proposals", "rating") })
        {
            var hidden = await FieldAsync(full, manager, resource, field, "hidden");
            Assert.True(hidden.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, $"{resource}.{field}: {hidden.Text("title")}");
            var given = await FieldAsync(full, manager, resource, field, "read_only");
            Assert.True(given.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, $"{resource}.{field}: {given.Text("title")}");
        }
    }

    [Fact]
    public async Task R2681_FR_ADM_ROL_07_a_rule_for_a_field_that_no_longer_exists_can_be_removed_and_never_travels()
    {
        const string Resource = "org.branches";
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var code = "g" + Guid.NewGuid().ToString("N")[..10];
        var made = await _h.PostAsync(admin, "/api/iam/roles", new { code, name = new { en = "Branches" } }, Ct);
        Done(made);
        var role = await _h.ScalarAsync<Guid>("select id from iam.roles where code = $1", Ct, code);
        Done(await PermissionsAsync(admin, role, "org.branches.read"));
        Done(await FieldAsync(admin, role, Resource, "class:personal", "hidden"));
        // As an upgrade leaves it: the field was withdrawn, the rule stayed.
        await _h.ExecAsync("insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, 'old_note', 'hidden', now(), $4, now(), $4)",
            Ct, Guid.CreateVersion7(), role, Resource, admin);
        Task<string[]> RulesAsync(Guid of) => _h.ScalarAsync<string[]>("select coalesce(array_agg(field_key order by field_key), '{}') from iam.field_policies where role_id = $1", Ct, of);

        // It is neither copied nor exported; the rule beside it is.
        var copied = await MakeAsync(admin, role);
        Done(copied);
        Assert.Equal(["class:personal"], await RulesAsync(copied.Json.GetProperty("id").GetGuid()));
        var file = await _h.GetAsync(admin, $"/api/iam/roles/export?codes={code}", Ct);
        Assert.Equal(HttpStatusCode.OK, file.Status);
        Assert.Contains("class:personal", file.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("old_note", file.Body, StringComparison.Ordinal);

        // It cannot be changed or set anew, only removed, and only where it is; the other rule can still be changed.
        foreach (var refused in new[] { await FieldAsync(admin, role, Resource, "old_note", "read_only"), await FieldAsync(admin, role, Resource, "never_was", null) })
        {
            Assert.Equal((HttpStatusCode.BadRequest, "errors.role.unknown_field"), (refused.Status, refused.Text("title")));
        }

        Done(await FieldAsync(admin, role, Resource, "old_note", null));
        Assert.Equal(["class:personal"], await RulesAsync(role));
        Assert.Equal(HttpStatusCode.BadRequest, (await FieldAsync(admin, role, Resource, "old_note", null)).Status);
    }
}
