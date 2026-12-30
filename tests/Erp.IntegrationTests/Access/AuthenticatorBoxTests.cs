#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// Slice G28 (CR-243, R-3450 to R-3456; FR-ADM-USR-20, -21, FR-ADM-ROL-04, FR-ADM-SEC-01, FR-KRN-IAM-14) with the real access engine and the shipped roles: what counts as a powerful role, the box
/// "needs an authenticator app" of each user, what the upgrade makes of it, and approving several gifts of one kind together.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class AuthenticatorBoxTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Everybody = "iam.mfa.required";
    private const string Together = "/api/iam/maker-checker-requests/approve-together";

    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset();
        return ValueTask.CompletedTask;
    }

    private static void Is(HttpStatusCode status, string? key, Answer answer) =>
        Assert.True(answer.Status == status && (key is null || answer.Text("title") == key), $"expected {status} {key}, got {answer.Status} {answer.Body}");

    private Task<Answer> BoxAsync(Guid by, Guid user, bool? required, string? reason = "asked for", string? code = null) =>
        _h.PostAsync(by, $"/api/iam/users/{user}/authenticator", new { required, reason }, Ct, code);

    private Task<Answer> DecideAsync(Guid by, Answer held, string decision = "approve", string? code = null) =>
        _h.PostAsync(by, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/{decision}", new { reason = "checked" }, Ct, code);

    private async Task<Answer> GiveAsync(Guid by, Guid user, string role, string? code = null) =>
        await _h.PostAsync(by, "/api/iam/user-roles", new { userId = user, roleId = await _h.RoleIdAsync(role, Ct, code), reason = "set-up" }, Ct, code);

    private async Task<IdentityPolicy> PolicyAsync(Guid user, string? code = null)
    {
        await using var owner = await _h.OwnerAsync(code, Ct);
        return await IdentitySettings.ReadAsync(owner, null, user, _h.Clock.UtcNow, Ct);
    }

    private async Task<System.Text.Json.JsonElement> ShownAsync(Guid by, Guid user, string? code = null) =>
        (await _h.GetAsync(by, $"/api/iam/users/{user}/access", Ct, code)).Json.GetProperty("authenticator");

    private Task<long> EventsAsync(Guid user, string code) =>
        _h.ScalarAsync<long>("select count(*) from iam.outbox_messages where aggregate_id = $1 and event_type = $2", Ct, user, code);

    private Task<string> NameAsync(Guid user) => _h.ScalarAsync<string>("select username from iam.users where id = $1", Ct, user);

    // ------------------------------------------------------------------ R-3450: what counts as powerful

    [Fact]
    [Trait("Requirement", "FR-ADM-ROL-04")]
    public async Task G28_R3450_FR_ADM_ROL_04_the_role_Employee_is_given_at_once_and_every_role_over_other_peoples_records_waits()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var second = await _h.UserAsync(Ct, null, "tenant_admin"); // somebody who could decide
        var person = await _h.UserAsync(Ct);
        foreach (var role in new[] { "employee", "business_user", "approver", "executive", "attendance_screen" })
        {
            Is(HttpStatusCode.Created, null, await GiveAsync(admin, person, role));
        }

        var ordinary = await PolicyAsync(person);
        Assert.False(ordinary.Mfa.Required);
        Assert.Equal(10, ordinary.Password.MinLength); // one's own payslip asks neither the strict password nor an authenticator

        foreach (var role in new[] { "line_manager", "hr_admin", "payroll_officer", "auditor", "tenant_admin" })
        {
            var held = await GiveAsync(admin, person, role);
            Is(HttpStatusCode.Accepted, null, held);
            Is(HttpStatusCode.OK, null, await DecideAsync(second, held, "reject"));
        }

        var manager = await PolicyAsync(await _h.UserAsync(Ct, null, "employee", "line_manager"));
        Assert.True(manager.Mfa.Required);
        Assert.Equal(14, manager.Password.MinLength);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-ROL-04")]
    public async Task G28_R3450_widening_an_everyday_role_to_other_people_waits_even_when_it_is_the_customers_own_Employee_role()
    {
        var code = await _h.ProvisionAsync("gb" + Guid.NewGuid().ToString("N")[..5], Ct);
        var (admin, second) = (await _h.UserAsync(Ct, code, "tenant_admin", "hr_admin", "payroll_manager"), await _h.UserAsync(Ct, code, "tenant_admin", "hr_admin", "payroll_manager"));
        const string Slips = "hrm.pay_results.read";
        var own = await _h.RoleAsync(Ct, [Slips], [("*", "own")], code: code);
        var person = await _h.UserAsync(Ct, code);
        await using var owner = await _h.OwnerAsync(code, Ct);
        var all = await AccessHarness.ScalarAsync<Guid>(owner, "select id from iam.data_scopes where code = 'all'", Ct);
        Is(HttpStatusCode.Created, null, await _h.PostAsync(admin, "/api/iam/user-roles", new { userId = person, roleId = own, reason = "own slips" }, Ct, code));

        // The same right for everybody's payslips is a powerful one: the reach is changed only with a second person, and then the person needs an authenticator.
        var wider = await _h.PutAsync(admin, $"/api/iam/roles/{own}/data-scopes", new { scopes = new[] { new { resource = "hrm.pay_results", dataScopeId = all } }, reason = "everybody" }, Ct, code);
        Is(HttpStatusCode.Accepted, null, wider);
        Assert.False((await PolicyAsync(person, code)).Mfa.Required);
        Is(HttpStatusCode.OK, null, await DecideAsync(second, wider, code: code));
        Assert.True((await PolicyAsync(person, code)).Mfa.Required);

        // The measure is what the product ships, never the customer's own version of the role Employee: a right added to it does not become an everyday one.
        var employee = await _h.RoleIdAsync("employee", Ct, code);
        await AccessHarness.ExecAsync(owner, "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = 'hrm.person_identifiers.reveal' on conflict do nothing", Ct, employee);
        await AccessSetup.EnsureAsync(owner, null, fx.Migrations.AccessFolders(["hrm"]), _h.Clock.UtcNow, Ct);
        Is(HttpStatusCode.Accepted, null, await GiveAsync(admin, await _h.UserAsync(Ct, code), "employee", code));
    }

    // ------------------------------------------------------------------ R-3451, R-3454: the box and its start value

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-21")]
    public async Task G28_R3451_FR_ADM_USR_21_ticking_the_box_is_in_force_at_once_for_anybody_and_is_recorded()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var person = await _h.UserAsync(Ct, null, "business_user");
        Is(HttpStatusCode.BadRequest, "errors.access.reason_required", await BoxAsync(admin, person, true, " "));
        Is(HttpStatusCode.BadRequest, null, await BoxAsync(admin, person, null));
        Is(HttpStatusCode.Forbidden, null, await BoxAsync(person, admin, true));
        Is(HttpStatusCode.NotFound, null, await BoxAsync(admin, Guid.CreateVersion7(), true));

        var before = await ShownAsync(admin, person);
        Assert.False(before.GetProperty("required").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, before.GetProperty("setUpBy").ValueKind);
        await _h.ExecAsync("insert into iam.password_history (id, user_id, password_hash, created_at, created_by) values ($1, $2, 'x', $3, $2)", Ct, Guid.CreateVersion7(), person, _h.Clock.UtcNow.AddDays(-90)); // activated long ago
        Is(HttpStatusCode.OK, null, await BoxAsync(admin, person, true));
        var policy = await PolicyAsync(person);
        Assert.True(policy.Mfa.Required);
        Assert.Equal(_h.Clock.UtcNow.ToUnixTimeSeconds(), policy.Mfa.RequiredSince!.Value.ToUnixTimeSeconds()); // the time to set the app up runs from the tick
        Assert.Equal(10, policy.Password.MinLength); // the box asks for the app, not for another password
        var shown = await ShownAsync(admin, person);
        Assert.True(shown.GetProperty("required").GetBoolean() && shown.GetProperty("byHand").GetBoolean(), shown.GetRawText());
        Assert.Equal(_h.Clock.UtcNow.AddDays(7).ToUnixTimeSeconds(), shown.GetProperty("setUpBy").GetDateTimeOffset().ToUnixTimeSeconds());
        var name = await NameAsync(person);
        var row = (await _h.GetAsync(admin, $"/api/iam/user-overview?search={name}", Ct)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.True(row.GetProperty("mfaRequired").GetBoolean());
        Assert.Equal(1L, await EventsAsync(person, IdentityEvents.MfaDemandSet));

        // A second tick changes nothing and is not another event; one's own box may be ticked.
        Is(HttpStatusCode.OK, null, await BoxAsync(admin, person, true));
        Assert.Equal(1L, await EventsAsync(person, IdentityEvents.MfaDemandSet));
        Is(HttpStatusCode.OK, null, await BoxAsync(admin, admin, true));
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-21")]
    public async Task G28_R3451_a_new_account_may_start_ticked_and_never_unticked()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        object Body(string name, bool? box) => new { username = name, email = name + "@access.test", displayName = name, language = "en", timeZone = "Asia/Karachi", status = "invited", mfaRequired = box };
        var name = "box" + Guid.NewGuid().ToString("N")[..10];
        var made = await _h.PostAsync(admin, "/api/iam/users", Body(name, true), Ct);
        Is(HttpStatusCode.Created, null, made);
        var user = await _h.ScalarAsync<Guid>("select id from iam.users where username = $1 and mfa_required and mfa_decided_at is not null", Ct, name);
        Assert.True((await PolicyAsync(user)).Mfa.Required);
        Assert.Equal(1L, await EventsAsync(user, IdentityEvents.MfaDemandSet));

        var off = await _h.PostAsync(admin, "/api/iam/users", Body(name + "x", false), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, off.Status);
        Assert.Contains("errors.user.mfa_off_at_start", off.Body, StringComparison.Ordinal);
        Is(HttpStatusCode.Created, null, await _h.PostAsync(admin, "/api/iam/users", Body(name + "y", null), Ct));
        Assert.True(await _h.ScalarAsync<bool>("select mfa_required is null from iam.users where username = $1", Ct, name + "y"));

        // The ordinary change of the record does not reach the box, and the database keeps an unticked box and its reasons together.
        var record = (await _h.GetAsync(admin, $"/api/iam/users/{user}", Ct)).Json;
        await _h.PutAsync(admin, $"/api/iam/users/{user}", new { username = name, displayName = "Changed", language = "en", timeZone = "Asia/Karachi", mfaRequired = false, rowVersion = record.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True((await PolicyAsync(user)).Mfa.Required);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync("update iam.users set mfa_required = false where id = $1", Ct, user));
        Assert.Equal("ck_users_mfa_box", refused.ConstraintName);
    }

    // ------------------------------------------------------------------ R-3452: unticking

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-14")]
    public async Task G28_R3452_FR_XM_32_unticking_waits_for_a_second_person_and_holds_only_against_the_reasons_it_was_asked_for()
    {
        var (admin, second) = (await _h.UserAsync(Ct, null, "tenant_admin"), await _h.UserAsync(Ct, null, "tenant_admin"));
        var person = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.True((await PolicyAsync(person)).Mfa.Required);
        Is(HttpStatusCode.Forbidden, "errors.user.mfa_own_box", await BoxAsync(admin, admin, false));

        var held = await BoxAsync(admin, person, false, "no phone");
        Is(HttpStatusCode.Accepted, null, held);
        Assert.True((await PolicyAsync(person)).Mfa.Required); // nothing is loosened yet
        var waiting = await ShownAsync(admin, person);
        Assert.True(waiting.GetProperty("waiting").GetBoolean());
        WebAnswers.Same("user-box-waiting", waiting, "required", "byHand", "forEverybody", "unticked", "waiting", "code"); // the page is tested with this answer
        Is(HttpStatusCode.BadRequest, "errors.user.mfa_off_waiting", await BoxAsync(second, person, false));
        Is(HttpStatusCode.Forbidden, null, await DecideAsync(admin, held)); // not one's own request

        // The approver reads why the box is ticked.
        var pending = (await _h.GetAsync(second, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == held.Json.GetProperty("requestId").GetGuid());
        Assert.Contains("changes.detail.tickedFor", pending.GetRawText(), StringComparison.Ordinal);
        Is(HttpStatusCode.OK, null, await DecideAsync(second, held));
        var policy = await PolicyAsync(person);
        Assert.False(policy.Mfa.Required);
        Assert.Equal(14, policy.Password.MinLength); // the strict password of a powerful role stays (R-3456)
        Assert.Equal(1L, await EventsAsync(person, IdentityEvents.MfaDemandEnded));
        var shown = await ShownAsync(admin, person);
        Assert.True(shown.GetProperty("unticked").GetBoolean() && !shown.GetProperty("required").GetBoolean(), shown.GetRawText());
        WebAnswers.Same("user-box-unticked", shown, "required", "byHand", "forEverybody", "unticked", "waiting");
        Is(HttpStatusCode.BadRequest, "errors.user.mfa_not_required", await BoxAsync(admin, person, false));

        // Another powerful role is a new reason: the box is ticked again, from the day of that role.
        await _h.AssignAsync(person, await _h.RoleIdAsync("payroll_manager", Ct), null, _h.Today, null, Ct);
        Assert.True((await PolicyAsync(person)).Mfa.Required);
        Is(HttpStatusCode.OK, null, await BoxAsync(admin, person, true)); // and a tick by hand forgets what it was unticked against
        Assert.False((await ShownAsync(admin, person)).GetProperty("unticked").GetBoolean());
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-14")]
    public async Task G28_R3452_a_request_to_untick_is_refused_when_the_box_or_the_roles_changed_since()
    {
        var (admin, second) = (await _h.UserAsync(Ct, null, "tenant_admin"), await _h.UserAsync(Ct, null, "tenant_admin"));
        var person = await _h.UserAsync(Ct, null, "business_user");
        Is(HttpStatusCode.OK, null, await BoxAsync(admin, person, true));
        var first = await BoxAsync(admin, person, false);
        Is(HttpStatusCode.Accepted, null, first);
        await _h.AssignAsync(person, await _h.RoleIdAsync("hr_admin", Ct), null, _h.Today, null, Ct);
        Is(HttpStatusCode.BadRequest, "errors.user.mfa_changed_meanwhile", await DecideAsync(second, first));
        Assert.True((await PolicyAsync(person)).Mfa.Required);
        Is(HttpStatusCode.OK, null, await DecideAsync(second, first, "reject"));

        // Only ticked by hand: unticking puts the box back to its start value and leaves nothing behind.
        var other = await _h.UserAsync(Ct, null, "business_user");
        Is(HttpStatusCode.OK, null, await BoxAsync(admin, other, true));
        var held = await BoxAsync(admin, other, false);
        Is(HttpStatusCode.OK, null, await DecideAsync(second, held));
        Assert.True(await _h.ScalarAsync<bool>("select mfa_required is null and mfa_waived_for is null from iam.users where id = $1", Ct, other));
        Assert.False((await PolicyAsync(other)).Mfa.Required);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-21")]
    public async Task G28_R3452_the_only_administrator_unticks_for_somebody_else_alone_and_a_customer_wide_rule_is_a_new_reason()
    {
        var code = await _h.ProvisionAsync("gc" + Guid.NewGuid().ToString("N")[..5], Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        await AccessHarness.ExecAsync(owner, "update iam.users set status = 'archived', updated_at = now() - interval '90 days' where not is_system", Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var person = await _h.UserAsync(Ct, code, "hr_admin");
        Is(HttpStatusCode.Forbidden, "errors.user.mfa_own_box", await BoxAsync(admin, admin, false, code: code));
        Is(HttpStatusCode.OK, null, await BoxAsync(admin, person, false, code: code));
        Assert.False((await PolicyAsync(person, code)).Mfa.Required);

        // The customer asks everybody from now on: that is a reason of its own, for the unticked person as well, and a role that asks it is another.
        var put = await _h.PutAsync(admin, "/api/cfg/settings/" + Everybody, new { layer = "tenant", value = true, reason = "everybody" }, Ct, code);
        Is(HttpStatusCode.OK, null, put);
        Assert.True((await PolicyAsync(person, code)).Mfa.Required);
        Assert.True((await ShownAsync(admin, person, code)).GetProperty("forEverybody").GetBoolean());

        // There is no value of the setting for one person any more: that is the box.
        var single = await _h.PutAsync(admin, "/api/cfg/settings/" + Everybody, new { layer = "user", scopeId = person, value = true, reason = "one" }, Ct, code);
        Assert.Equal(HttpStatusCode.BadRequest, single.Status);
    }

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-21")]
    public async Task G28_R3452_R2982_the_administrator_of_one_company_changes_the_box_only_of_accounts_that_stay_in_it()
    {
        var code = await _h.ProvisionAsync("gd" + Guid.NewGuid().ToString("N")[..5], Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        await AccessHarness.ExecAsync(owner, "update iam.users set status = 'archived', updated_at = now() - interval '90 days' where not is_system", Ct);
        var first = await AccessHarness.ScalarAsync<Guid>(owner, "select id from org.companies where not is_deleted", Ct);
        var all = await _h.UserAsync(Ct, code, "tenant_admin");
        var made = await _h.PostAsync(all, "/api/org/companies", new
        {
            code = "SECOND", nameI18n = new { en = "Second" }, legalName = "Second (Private) Limited", countryCode = "PK", baseCurrencyCode = "PKR", defaultLanguage = "en", costCenterModel = "none", status = "active",
        }, Ct, code);
        Is(HttpStatusCode.Created, null, made);
        var other = made.Json.GetProperty("id").GetGuid();
        async Task<Guid> OfAsync(string role, Guid? company)
        {
            var user = await _h.UserAsync(Ct, code);
            await _h.AssignAsync(user, await _h.RoleIdAsync(role, Ct, code), company, _h.Today.AddDays(-1), null, Ct, code);
            return user;
        }

        var here = await OfAsync("tenant_admin", first);
        var inside = await OfAsync("hr_admin", first);
        var outside = await OfAsync("hr_admin", other);
        var wide = await OfAsync("hr_admin", null);
        foreach (var user in new[] { outside, wide })
        {
            foreach (var ticked in new[] { true, false })
            {
                Assert.True((await BoxAsync(here, user, ticked, code: code)).Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden);
            }
        }

        // Inside the company the administrator of all companies is the second person.
        var held = await BoxAsync(here, inside, false, code: code);
        Is(HttpStatusCode.Accepted, null, held);
        Is(HttpStatusCode.OK, null, await DecideAsync(all, held, code: code));
        Assert.False((await PolicyAsync(inside, code)).Mfa.Required);

        // The other way round: the administrator of that company counts as the second person, of another one not.
        var again = await OfAsync("hr_admin", first);
        var asked = await BoxAsync(all, again, false, code: code);
        Is(HttpStatusCode.Accepted, null, asked);
        Assert.True((await DecideAsync(await OfAsync("tenant_admin", other), asked, code: code)).Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden);
        Is(HttpStatusCode.OK, null, await DecideAsync(here, asked, code: code));
    }

    // ------------------------------------------------------------------ R-3453: the upgrade

    [Fact]
    [Trait("Requirement", "FR-ADM-USR-21")]
    public async Task G28_R3453_the_upgrade_turns_single_values_into_boxes_and_names_who_is_no_longer_asked()
    {
        var code = await _h.ProvisionAsync("ge" + Guid.NewGuid().ToString("N")[..5], Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        var folders = fx.Migrations.AccessFolders(["hrm"]);
        async Task<AuthenticatorUpgrade?> MigrateAsync() => (await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct)).Authenticator;
        Assert.Null(await MigrateAsync()); // a customer made by this release has nothing to turn over

        var (single, employee, withApp, manager) = (await _h.UserAsync(Ct, code, "business_user"), await _h.UserAsync(Ct, code, "employee"), await _h.UserAsync(Ct, code, "employee"), await _h.UserAsync(Ct, code, "line_manager"));
        var off = await _h.UserAsync(Ct, code, "business_user");
        var since = _h.Clock.UtcNow.AddDays(-30);
        // As the release before wrote it: every sensitive right counted, and the setting could be set for one person.
        await AccessHarness.ExecAsync(owner, "update iam.permissions set everyday_scope = null", Ct);
        foreach (var (user, value) in new[] { (single, "true"), (off, "false") })
        {
            await AccessHarness.ExecAsync(owner, """
                insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by) values ($1, 'iam.mfa.required', 'user', $2, $3::jsonb, $4, $5, $4, $5)
                """, Ct, Guid.CreateVersion7(), user, value, since, BaselineSeed.SystemUserId);
        }

        await AccessHarness.ExecAsync(owner, """
            insert into iam.mfa_devices (id, user_id, kind, label, secret, status, created_at, created_by, updated_at, updated_by) values ($1, $2, 'totp', 'phone', '\x00', 'active', now(), $3, now(), $3)
            """, Ct, Guid.CreateVersion7(), withApp, BaselineSeed.SystemUserId);
        Assert.True((await PolicyAsync(employee, code)).Mfa.Required); // what the old rule asked

        var named = await MigrateAsync();
        Assert.NotNull(named);
        Assert.Equal((1, 2, 1), (named.TickedFromSetting, named.NoLongerAsked, named.NoLongerAskedWithApp));
        Assert.True(named.Ticked >= 2, named.ToString()); // the single one and the manager at least (and the first administrator of the customer)
        var policy = await PolicyAsync(single, code);
        Assert.Equal((true, since.ToUnixTimeSeconds()), (policy.Mfa.Required, policy.Mfa.RequiredSince!.Value.ToUnixTimeSeconds())); // no new time to set it up
        Assert.False((await PolicyAsync(employee, code)).Mfa.Required);
        Assert.False((await PolicyAsync(off, code)).Mfa.Required);
        Assert.True((await PolicyAsync(manager, code)).Mfa.Required);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from cfg.setting_values where setting_key = 'iam.mfa.required' and layer = 'user'", Ct));
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.mfa_devices where user_id = $1 and status = 'active'", Ct, withApp)); // the app stays
        Assert.Null(await MigrateAsync()); // said once
    }

    // ------------------------------------------------------------------ R-3455: several gifts approved together

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-14")]
    public async Task G28_R3455_FR_KRN_IAM_14_gifts_approved_together_are_decided_one_by_one_and_a_refused_one_stops_nobody_else()
    {
        var (admin, second) = (await _h.UserAsync(Ct, null, "tenant_admin"), await _h.UserAsync(Ct, null, "tenant_admin"));
        var third = await _h.UserAsync(Ct, null, "tenant_admin");
        var people = new List<Guid>();
        var ids = new List<Guid>();
        async Task<Guid> AskAsync(Guid by, Guid to)
        {
            var held = await GiveAsync(by, to, "line_manager");
            Is(HttpStatusCode.Accepted, null, held);
            return held.Json.GetProperty("requestId").GetGuid();
        }

        async Task<Guid> OneAsync()
        {
            people.Add(await _h.UserAsync(Ct));
            return await AskAsync(admin, people[^1]);
        }

        ids.Add(await OneAsync());
        ids.Add(await AskAsync(second, await _h.UserAsync(Ct))); // the approver's own request
        ids.Add(await OneAsync());
        ids.Add(await AskAsync(admin, second)); // a gift to the approver
        var gone = await OneAsync(); // decided by somebody else in between
        Is(HttpStatusCode.OK, null, await _h.PostAsync(third, $"/api/iam/maker-checker-requests/{gone}/reject", new { reason = "no" }, Ct));
        ids.Add(gone);
        ids.Add(Guid.CreateVersion7()); // unknown
        ids.Add(await OneAsync());

        // Without the right, or with another number than the one confirmed, nothing happens at all.
        Is(HttpStatusCode.Forbidden, null, await _h.PostAsync(await _h.UserAsync(Ct, null, "business_user"), Together, new { ids, confirmedCount = ids.Count, reason = "ok" }, Ct));
        foreach (int? count in new int?[] { ids.Count - 1, null })
        {
            Is(HttpStatusCode.BadRequest, "errors.maker_checker.together_count", await _h.PostAsync(second, Together, new { ids, confirmedCount = count, reason = "ok" }, Ct));
        }

        Is(HttpStatusCode.BadRequest, "errors.maker_checker.together_count", await _h.PostAsync(second, Together, new { ids = Array.Empty<Guid>(), confirmedCount = 0, reason = "ok" }, Ct));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.maker_checker_requests where id = any($1) and status = 'approved'", Ct, (object)ids.ToArray()));

        var answer = await _h.PostAsync(second, Together, new { ids, confirmedCount = ids.Count, reason = "new managers" }, Ct);
        Is(HttpStatusCode.OK, null, answer);
        Assert.Equal((3, 4), (answer.Json.GetProperty("approved").GetInt32(), answer.Json.GetProperty("refused").GetInt32()));
        var results = answer.Json.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(ids, results.Select(r => r.GetProperty("requestId").GetGuid())); // in the order they were sent, each one named
        Assert.Equal(["approved", "refused", "approved", "refused", "refused", "refused", "approved"], results.Select(r => r.GetProperty("outcome").GetString()));
        Assert.All(results, r => Assert.Equal(r.GetProperty("outcome").GetString() != "approved", r.GetProperty("error").ValueKind == System.Text.Json.JsonValueKind.String));
        var manager = await _h.RoleIdAsync("line_manager", Ct);
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from iam.user_roles where role_id = $1 and user_id = any($2)", Ct, manager, (object)people.ToArray()));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.user_roles where role_id = $1 and user_id = $2", Ct, manager, second));
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from iam.maker_checker_requests where id = any($1) and status = 'approved' and decided_by = $2", Ct, (object)ids.ToArray(), second));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-15")]
    public async Task G28_R3455_only_gifts_of_one_kind_go_together_and_segregation_of_duties_is_asked_for_each()
    {
        var code = await _h.ProvisionAsync("gf" + Guid.NewGuid().ToString("N")[..5], Ct);
        var (admin, second) = (await _h.UserAsync(Ct, code, "tenant_admin"), await _h.UserAsync(Ct, code, "tenant_admin"));
        await fx.SetClaimAsync(code, "addons", new System.Text.Json.Nodes.JsonArray(SodCodes.Entitlement), Ct);
        var (one, two) = (await _h.UserAsync(Ct, code), await _h.UserAsync(Ct, code));
        async Task<Guid> AskAsync(Guid to, string role)
        {
            _h.Clock.Advance(TimeSpan.FromMinutes(1)); // the list is in the order of asking
            var held = await GiveAsync(admin, to, role, code);
            Is(HttpStatusCode.Accepted, null, held);
            return held.Json.GetProperty("requestId").GetGuid();
        }

        var setting = await _h.PutAsync(admin, "/api/iam/settings/iam.maker_checker.sensitive_roles", new { value = false, reason = "off" }, Ct, code);
        Is(HttpStatusCode.Accepted, null, setting);
        var gift = await AskAsync(one, "payroll_officer");
        Is(HttpStatusCode.BadRequest, "errors.maker_checker.together_kinds",
            await _h.PostAsync(second, Together, new { ids = new[] { gift, setting.Json.GetProperty("requestId").GetGuid() }, confirmedCount = 2, reason = "ok" }, Ct, code));
        Is(HttpStatusCode.BadRequest, "errors.maker_checker.together_kinds",
            await _h.PostAsync(second, Together, new { ids = new[] { setting.Json.GetProperty("requestId").GetGuid() }, confirmedCount = 1, reason = "ok" }, Ct, code));

        // Nobody may hold both roles: the two gifts to the same person stand in each other's way as long as both wait (R-848), so each is refused with the rule named; the gift to somebody else goes through.
        Guid[] ids = [gift, await AskAsync(one, "hr_admin"), await AskAsync(two, "payroll_officer")]; // asked before the rule was there
        WebAnswers.Same("pending-gifts", (await _h.GetAsync(second, "/api/iam/maker-checker-requests/pending", Ct, code)).Json, "kind", "label", "type", "canApprove");
        const string OnlyIn = """
            select min(p.code) from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id join iam.roles r on r.id = rp.role_id
            where r.code = $1 and p.code not in (select q.code from iam.role_permissions o join iam.permissions q on q.id = o.permission_id join iam.roles s on s.id = o.role_id where s.code = $2)
            """;
        await using var owner = await _h.OwnerAsync(code, Ct);
        var (left, right) = (await AccessHarness.ScalarAsync<string>(owner, OnlyIn, Ct, "payroll_officer", "hr_admin"), await AccessHarness.ScalarAsync<string>(owner, OnlyIn, Ct, "hr_admin", "payroll_officer"));
        var rule = await _h.PostAsync(admin, "/api/iam/sod/rules", new { code = "test.pay_two", name = new { en = "Pay", ur = "Pay" }, severity = "block", scope = "user", left, right, reason = "test" }, Ct, code);
        Is(HttpStatusCode.Accepted, null, rule);
        Is(HttpStatusCode.OK, null, await DecideAsync(second, rule, code: code));
        var answer = await _h.PostAsync(second, Together, new { ids, confirmedCount = 3, reason = "payroll team" }, Ct, code);
        Is(HttpStatusCode.OK, null, answer);
        WebAnswers.Same("approve-together", answer.Json, "outcome", "error", "approved", "refused", "code", "severity");
        var results = answer.Json.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(["refused", "refused", "approved"], results.Select(r => r.GetProperty("outcome").GetString()));
        Assert.Equal("test.pay_two", results[0].GetProperty("sod").EnumerateArray().First().GetProperty("code").GetString());
    }
}
