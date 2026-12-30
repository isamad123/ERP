#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Access;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// Who administers a customer with one company and with several (S1.94, review rulings R-2980 to R-2983; FR-KRN-IAM-12, FR-KRN-IAM-14, FR-ADM-USR-03, FR-ADM-NAV-02), with the real access engine and
/// the shipped roles. Every case has a customer of its own, because the set of its administrators and companies matters.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SharedAdministrationTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string NobodyElse = "errors.maker_checker.nobody_else";
    private const string LastAdmin = "errors.tenant_admin.last_admin";
    private const string AllCompanies = "errors.access.all_companies";
    private const string NotCovered = "errors.user.reach_not_covered";
    private const string SensitiveRoles = "/api/iam/settings/iam.maker_checker.sensitive_roles";

    private AccessHarness _h = null!;
    private string _code = null!;
    private Guid _first;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        _code = await _h.ProvisionAsync("sh" + Guid.NewGuid().ToString("N")[..5], Ct);
        await using var owner = await _h.OwnerAsync(_code, Ct);
        _first = await AccessHarness.ScalarAsync<Guid>(owner, "select id from org.companies where not is_deleted", Ct); // exactly one, as provisioned
        // Provisioning invites a first administrator of all companies; here only the people of the case count.
        await AccessHarness.ExecAsync(owner, "update iam.users set status = 'archived' where not is_system", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<Guid> AdminAsync() => _h.UserAsync(Ct, _code, "tenant_admin");

    private async Task<Guid> PersonAsync(string role, Guid? company)
    {
        var user = await _h.UserAsync(Ct, _code);
        await GiveAsync(user, role, company);
        return user;
    }

    private async Task GiveAsync(Guid user, string role, Guid? company) =>
        await _h.AssignAsync(user, await _h.RoleIdAsync(role, Ct, _code), company, _h.Today.AddDays(-1), null, Ct, _code);

    private static object CompanyBody(string code, string status = "active") => new
    {
        code, nameI18n = new { en = "Company " + code }, legalName = "Company " + code + " (Private) Limited", countryCode = "PK", baseCurrencyCode = "PKR",
        defaultLanguage = "en", costCenterModel = "none", status,
    };

    private Task<Answer> AddCompanyAsync(Guid by, string status = "active") => _h.PostAsync(by, "/api/org/companies", CompanyBody("C" + Guid.NewGuid().ToString("N")[..7].ToUpperInvariant(), status), Ct, _code);

    /// <summary>A second company, written as the database owner: the rule about who may add one has its own case.</summary>
    private async Task<Guid> SecondCompanyAsync()
    {
        var by = await AdminAsync();
        var made = await AddCompanyAsync(by);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        await using var owner = await _h.OwnerAsync(_code, Ct);
        await AccessHarness.ExecAsync(owner, "update iam.users set status = 'archived' where id = $1", Ct, by);
        return made.Json.GetProperty("id").GetGuid();
    }

    private Task<Answer> RoleToAsync(Guid by, Guid to, Guid role, Guid? company = null) =>
        _h.PostAsync(by, "/api/iam/user-roles", new { userId = to, roleId = role, companyId = company, reason = "set-up" }, Ct, _code);

    private Task<Answer> StatusAsync(Guid by, Guid user, string status = "disabled") => _h.PostAsync(by, $"/api/iam/users/{user}/status", new { status, reason = "left" }, Ct, _code);

    private Task<Answer> DecideAsync(Guid by, Answer held, string decision = "approve") =>
        _h.PostAsync(by, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/{decision}", new { reason = "checked" }, Ct, _code);

    private static void Is(HttpStatusCode status, string? key, Answer answer) =>
        Assert.True(answer.Status == status && (key is null || answer.Text("title") == key), $"expected {status} {key}, got {answer.Status} {answer.Body}");

    private async Task<long> WaitingAsync()
    {
        await using var owner = await _h.OwnerAsync(_code, Ct);
        return await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.maker_checker_requests where status = 'pending'", Ct);
    }

    // ------------------------------------------------------------------ R-2980: somebody can always decide what the companies share

    [Fact]
    public async Task S194_R2980_FR_KRN_IAM_14_a_change_nobody_else_could_decide_is_refused_at_once_with_the_way_out()
    {
        var other = await SecondCompanyAsync();
        var all = await AdminAsync();
        await PersonAsync("tenant_admin", other); // looks after one company, so decides nothing of the whole customer
        var person = await _h.UserAsync(Ct, _code);
        var admin = await _h.RoleIdAsync("tenant_admin", Ct, _code);

        Is(HttpStatusCode.BadRequest, NobodyElse, await RoleToAsync(all, person, admin));
        var role = await _h.RoleAsync(Ct, ["iam.users.read"], code: _code);
        Is(HttpStatusCode.BadRequest, NobodyElse, await _h.PutAsync(all, $"/api/iam/roles/{role}/permissions", new { permissions = new[] { "iam.users.read", "iam.users.unlock" }, reason = "wider" }, Ct, _code));
        Is(HttpStatusCode.BadRequest, NobodyElse, await _h.PutAsync(all, "/api/cfg/settings/cfg.texts.requires_approval", new { layer = "tenant", value = true, reason = "four eyes" }, Ct, _code));
        Assert.Equal(0L, await WaitingAsync()); // nothing is left waiting

        // The way out the message names: the only administrator of all companies may switch the second approval off at once, appoint a second one and switch it on again.
        Is(HttpStatusCode.OK, null, await _h.PutAsync(all, SensitiveRoles, new { value = false, reason = "appoint a second" }, Ct, _code));
        Is(HttpStatusCode.Created, null, await RoleToAsync(all, person, admin));
        Is(HttpStatusCode.OK, null, await _h.PutAsync(all, SensitiveRoles, new { value = true, reason = "two now" }, Ct, _code));

        // With two of them the same change waits, and the second decides it; switching the rule off waits as well.
        var held = await RoleToAsync(all, await _h.UserAsync(Ct, _code), admin);
        Is(HttpStatusCode.Accepted, null, held);
        Is(HttpStatusCode.OK, null, await DecideAsync(person, held));
        Is(HttpStatusCode.Accepted, null, await _h.PutAsync(all, SensitiveRoles, new { value = false, reason = "again" }, Ct, _code));
    }

    [Fact]
    public async Task S194_R2980_FR_XM_32_whoever_gains_or_lacks_what_is_given_does_not_count_as_the_second_person()
    {
        await SecondCompanyAsync();
        var (one, two) = (await AdminAsync(), await AdminAsync());

        // Asked by one administrator for the other, with no third: the one who gains it never approves.
        var hr = await _h.RoleIdAsync("hr_admin", Ct, _code);
        Is(HttpStatusCode.BadRequest, NobodyElse, await RoleToAsync(one, two, hr));
        Is(HttpStatusCode.Accepted, null, await RoleToAsync(one, await _h.UserAsync(Ct, _code), hr));

        // A role of the customer's own needs its permissions held by the approver too (ruling Q6): the second administrator holds none of HR.
        var custom = await _h.RoleAsync(Ct, ["hrm.person_identifiers.reveal"], [("*", "all")], code: _code);
        await _h.AssignAsync(one, custom, null, _h.Today.AddDays(-1), null, Ct, _code);
        await GiveAsync(one, "hr_admin", null);
        var third = await _h.UserAsync(Ct, _code);
        Is(HttpStatusCode.BadRequest, NobodyElse, await RoleToAsync(one, third, custom));
        await GiveAsync(two, "hr_admin", null);
        Is(HttpStatusCode.Accepted, null, await RoleToAsync(one, third, custom));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task S194_R2980_FR_ADM_USR_03_the_last_administrator_of_all_companies_stays_whoever_administers_one(bool throughGroup)
    {
        var other = await SecondCompanyAsync();
        Guid last;
        if (throughGroup)
        {
            last = await _h.UserAsync(Ct, _code);
            await using var owner = await _h.OwnerAsync(_code, Ct);
            await AccessHarness.ExecAsync(owner, """
                with g as (insert into iam.user_groups (id, code, name_i18n, created_at, created_by, updated_at, updated_by) values (gen_random_uuid(), 'admins', '{"en":"Administrators"}', now(), $1, now(), $1) returning id),
                m as (insert into iam.user_group_members (group_id, user_id) select id, $1 from g)
                insert into iam.user_group_roles (id, group_id, role_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), g.id, r.id, 'test', $2, now(), $1, now(), $1 from g, iam.roles r where r.code = 'tenant_admin'
                """, Ct, last, _h.Today.AddDays(-1));
        }
        else
        {
            last = await AdminAsync();
        }

        var ofOne = await PersonAsync("tenant_admin", other);
        Is(HttpStatusCode.Forbidden, NotCovered, await StatusAsync(ofOne, last)); // R-2982
        Is(HttpStatusCode.BadRequest, LastAdmin, await StatusAsync(last, last));
        var second = await AdminAsync();
        Is(HttpStatusCode.NoContent, null, await OkAsync(StatusAsync(second, last)));
        Is(HttpStatusCode.BadRequest, LastAdmin, await StatusAsync(second, second));

        static async Task<Answer> OkAsync(Task<Answer> task) => await task is { Status: HttpStatusCode.OK } a ? a with { Status = HttpStatusCode.NoContent } : await task;
    }

    [Fact]
    public async Task S194_R2980_a_customer_without_an_administrator_of_all_companies_still_keeps_its_last_one()
    {
        var other = await SecondCompanyAsync();
        var only = await PersonAsync("tenant_admin", other);
        Is(HttpStatusCode.BadRequest, LastAdmin, await StatusAsync(only, only));
        var another = await PersonAsync("tenant_admin", other);
        Assert.True((int)(await StatusAsync(only, another)).Status is 200 or 204);
    }

    [Fact]
    public async Task S194_R2980_FR_ADM_ONB_01_the_checklist_asks_for_two_administrators_of_all_companies()
    {
        async Task<string> StatusOfItemAsync(Guid by)
        {
            var list = await _h.GetAsync(by, $"/api/cfg/readiness/?companyId={_first}", Ct, _code);
            Assert.True(list.Status == HttpStatusCode.OK, list.Body);
            return Find(list.Json)!;

            static string? Find(JsonElement e) => e.ValueKind switch
            {
                JsonValueKind.Object when e.GetRawText().Contains("other_administrator", StringComparison.Ordinal) =>
                    e.EnumerateObject().Select(p => Find(p.Value)).FirstOrDefault(v => v is not null) ?? e.GetRawText(),
                JsonValueKind.Array => e.EnumerateArray().Select(Find).FirstOrDefault(v => v is not null),
                _ => null,
            };
        }

        const string Missing = "setup.messages.other_administrator_missing";
        var other = await SecondCompanyAsync();
        var all = await AdminAsync();
        await PersonAsync("tenant_admin", other);
        Assert.Contains(Missing, await StatusOfItemAsync(all), StringComparison.Ordinal);
        await AdminAsync();
        Assert.DoesNotContain(Missing, (await _h.GetAsync(all, $"/api/cfg/readiness/?companyId={_first}", Ct, _code)).Body, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ R-2981: a customer with one company

    [Fact]
    public async Task S194_R2981_FR_KRN_IAM_12_a_role_for_the_only_company_covers_the_whole_customer_until_there_is_a_second_one()
    {
        var one = await PersonAsync("tenant_admin", _first);
        await GiveAsync(one, "hr_admin", _first);
        var two = await PersonAsync("tenant_admin", _first);
        Task<Answer> OptionListAsync() => _h.PostAsync(one, "/api/cfg/option-lists", new { code = "l" + Guid.NewGuid().ToString("N")[..9], name = new { en = "Blood group", ur = "گروپ" } }, Ct, _code);
        Task<Answer> DocumentTypeAsync() => _h.PostAsync(one, "/api/hrm/document-types", new { code = "d" + Guid.NewGuid().ToString("N")[..9], labelEn = "Permit" }, Ct, _code);
        async Task<bool> OfferedAsync() => (await _h.GetAsync(one, "/api/kernel/me", Ct, _code)).Json.GetProperty("permissions").EnumerateArray().Any(p => p.GetProperty("code").GetString() == "cfg.option_lists.create");

        Is(HttpStatusCode.Created, null, await OptionListAsync());
        Is(HttpStatusCode.Created, null, await DocumentTypeAsync());
        Assert.True(await OfferedAsync());

        // An approval of a change of the whole customer: asked by one of them, decided by the other.
        var role = await _h.RoleAsync(Ct, ["iam.users.read"], code: _code);
        var held = await _h.PutAsync(one, $"/api/iam/roles/{role}/permissions", new { permissions = new[] { "iam.users.read", "iam.users.unlock" }, reason = "wider" }, Ct, _code);
        Is(HttpStatusCode.Accepted, null, held);
        Is(HttpStatusCode.OK, null, await DecideAsync(two, held));

        // They are the administrators of the customer: the last of them stays, and there is somebody for a second company only after one is given the role for all.
        Is(HttpStatusCode.BadRequest, "errors.tenant_admin.needed_before_second_company", await AddCompanyAsync(one));
        Is(HttpStatusCode.BadRequest, "errors.tenant_admin.needed_before_second_company", await AddCompanyAsync(one, "inactive"));
        var forAll = await RoleToAsync(one, await _h.UserAsync(Ct, _code), await _h.RoleIdAsync("tenant_admin", Ct, _code));
        Is(HttpStatusCode.Accepted, null, forAll);
        Is(HttpStatusCode.OK, null, await DecideAsync(two, forAll));
        Is(HttpStatusCode.Created, null, await AddCompanyAsync(one));

        // From now on the role for the first company is for that company only.
        Is(HttpStatusCode.Forbidden, AllCompanies, await OptionListAsync());
        Is(HttpStatusCode.Forbidden, AllCompanies, await DocumentTypeAsync());
        Assert.False(await OfferedAsync());
        Is(HttpStatusCode.Forbidden, null, await AddCompanyAsync(one));

        // R-2986: archiving all companies but one does not give the role back what it had before; the archived one counts.
        await using var owner = await _h.OwnerAsync(_code, Ct);
        await AccessHarness.ExecAsync(owner, "update org.companies set is_deleted = true, deleted_at = now(), deleted_by = created_by where id <> $1", Ct, _first);
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from org.companies where not is_deleted", Ct));
        Is(HttpStatusCode.Forbidden, AllCompanies, await OptionListAsync());
        Is(HttpStatusCode.Forbidden, AllCompanies, await DocumentTypeAsync());
        Assert.False(await OfferedAsync());
    }

    [Fact]
    public async Task S194_R2981_FR_KRN_IAM_12_migrate_names_a_customer_whose_administrators_are_all_of_one_company()
    {
        var folders = fx.Migrations.AccessFolders(["hrm"]);
        async Task<bool> NamedAsync()
        {
            await using var owner = await _h.OwnerAsync(_code, Ct);
            return (await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct)).NoAdministratorOfAllCompanies;
        }

        await PersonAsync("tenant_admin", _first);
        Assert.False(await NamedAsync()); // one company: the role covers all
        await SecondCompanyAsync();
        Assert.True(await NamedAsync());
        await AdminAsync();
        Assert.False(await NamedAsync());
    }

    // ------------------------------------------------------------------ R-2982: accounts that reach further

    [Fact]
    public async Task S194_R2982_FR_ADM_USR_03_an_account_is_taken_over_only_by_whoever_covers_every_company_it_reaches()
    {
        var other = await SecondCompanyAsync();
        var all = await AdminAsync();
        await AdminAsync();
        var ofOne = await PersonAsync("tenant_admin", _first);
        async Task<Answer[]> TryAsync(Guid by, Guid user)
        {
            var path = $"/api/iam/users/{user}/";
            return
            [
                await _h.PostAsync(by, path + "email", new { email = "n" + Guid.NewGuid().ToString("N")[..9] + "@access.test", reason = "new address" }, Ct, _code),
                await _h.PostAsync(by, path + "reset-mfa", new { reason = "lost phone" }, Ct, _code),
                await _h.PostAsync(by, path + "password-reset-link", new { reason = "forgot" }, Ct, _code),
                await _h.PostAsync(by, path + "invitation", new { }, Ct, _code),
                await _h.PostAsync(by, path + "status", new { status = "locked", reason = "check" }, Ct, _code),
                await RenameAsync(by, user),
            ];
        }

        // Every field of the record as it is, but the name to sign in with (R-2988).
        async Task<Answer> RenameAsync(Guid by, Guid user, bool rename = true)
        {
            var now = (await _h.GetAsync(all, $"/api/iam/users/{user}", Ct, _code)).Json;
            string? Of(string name) => now.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return await _h.PutAsync(by, $"/api/iam/users/{user}", new
            {
                username = rename ? "n" + Guid.NewGuid().ToString("N")[..12] : Of("username"), email = Of("email"), displayName = rename ? Of("displayName") : "Other Name", defaultCompanyId = Of("defaultCompanyId"),
                language = Of("language"), timeZone = Of("timeZone"), employeeRef = Of("employeeRef"), accessValidTo = Of("accessValidTo"), rowVersion = now.GetProperty("rowVersion").GetInt64(),
            }, Ct, _code);
        }

        foreach (var reach in new Guid?[] { null, other })
        {
            var wide = await PersonAsync("hr_admin", reach);
            await GiveAsync(wide, "hr_admin", _first); // also in the administrator's own company
            Assert.All(await TryAsync(ofOne, wide), a => Is(HttpStatusCode.Forbidden, NotCovered, a));
            Is(HttpStatusCode.OK, null, await RenameAsync(ofOne, wide, rename: false)); // the rest of the record stays with the permission
            Assert.All(await TryAsync(all, wide), a => Assert.NotEqual(HttpStatusCode.Forbidden, a.Status));

            // Unlocking gives nobody the account (R-2984).
            await StatusAsync(all, wide, "locked");
            Is(HttpStatusCode.NoContent, null, await _h.PostAsync(ofOne, $"/api/iam/users/{wide}/unlock", new { reason = "checked" }, Ct, _code));
        }

        // A role that starts later counts, and so does one through a group; an account of the administrator's own company, or without a role, is theirs as before.
        var later = await PersonAsync("business_user", _first);
        await _h.AssignAsync(later, await _h.RoleIdAsync("hr_admin", Ct, _code), other, _h.Today.AddDays(10), null, Ct, _code);
        Assert.All(await TryAsync(ofOne, later), a => Is(HttpStatusCode.Forbidden, NotCovered, a));
        // R-2984: what everybody has, given for all companies (the usual choice on the page) or for another one, is no reach either: three shipped roles are for ordinary people.
        var employee = await PersonAsync("employee", null);
        await GiveAsync(employee, "business_user", null);
        await GiveAsync(employee, "approver", other);
        foreach (var near in new[] { await PersonAsync("hr_admin", _first), await _h.UserAsync(Ct, _code), employee })
        {
            var answers = await TryAsync(ofOne, near);
            Assert.All(answers, a => Assert.NotEqual(HttpStatusCode.Forbidden, a.Status));
            Assert.All(new[] { answers[0], answers[1], answers[4], answers[5] }, a => Assert.True((int)a.Status is >= 200 and < 300, a.Body));
        }

        // R-2989: a role counts for what it gives, marked sensitive or not: the shipped executive sees the whole customer and holds nothing marked so.
        Assert.All(await TryAsync(ofOne, await PersonAsync("executive", null)), a => Is(HttpStatusCode.Forbidden, NotCovered, a));

        // A shipped Company Admin looks after ordinary people of the whole customer, as before. In a role of the customer's own the same rights count when they reach further than the shipped role gives them.
        var companyAdmin = await PersonAsync("company_admin", _first);
        var ordinary = await PersonAsync("employee", null);
        Is(HttpStatusCode.OK, null, await RenameAsync(companyAdmin, ordinary));
        await StatusAsync(all, ordinary, "locked");
        Is(HttpStatusCode.NoContent, null, await _h.PostAsync(companyAdmin, $"/api/iam/users/{ordinary}/unlock", new { reason = "checked" }, Ct, _code));
        Is(HttpStatusCode.Forbidden, NotCovered, await RenameAsync(companyAdmin, await PersonAsync("tenant_admin", null)));
        await using var owner = await _h.OwnerAsync(_code, Ct);
        foreach (var (permission, scope, refused) in new[] { ("hrm.benefit_claims.create", "own", false), ("hrm.benefit_claims.create", "all", true), ("iam.roles.manage", "own", true),
            ("hrm.persons.read", "own", false), ("hrm.persons.read", "all", true), ("hrm.persons.update", "own", true) })
        {
            var role = await _h.RoleAsync(Ct, [permission], code: _code);
            await AccessHarness.ExecAsync(owner, "delete from iam.role_data_scopes where role_id = $1", Ct, role);
            await AccessHarness.ExecAsync(owner, "insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, '*', id from iam.data_scopes where code = $2", Ct, role, scope);
            var person = await _h.UserAsync(Ct, _code);
            await _h.AssignAsync(person, role, null, _h.Today.AddDays(-1), null, Ct, _code);
            var answer = await StatusAsync(ofOne, person);
            Is(refused ? HttpStatusCode.Forbidden : HttpStatusCode.OK, refused ? NotCovered : null, answer);
        }
    }

    [Fact]
    public async Task S194_R2982_FR_KRN_IAM_14_a_waiting_change_of_address_is_decided_by_whoever_covers_the_account()
    {
        var other = await SecondCompanyAsync();
        var (all, second) = (await AdminAsync(), await AdminAsync());
        var ofOne = await PersonAsync("tenant_admin", _first);
        async Task<Answer> AskAsync(Guid user) =>
            await _h.PostAsync(all, $"/api/iam/users/{user}/email", new { email = "n" + Guid.NewGuid().ToString("N")[..9] + "@access.test", reason = "new address" }, Ct, _code);

        var far = await AskAsync(await PersonAsync("tenant_admin", other)); // privileged, so it waits
        Is(HttpStatusCode.Accepted, null, far);
        Assert.DoesNotContain(far.Json.GetProperty("requestId").GetString()!, (await _h.GetAsync(ofOne, "/api/iam/maker-checker-requests/pending", Ct, _code)).Body, StringComparison.Ordinal);
        Is(HttpStatusCode.Forbidden, null, await DecideAsync(ofOne, far));
        Is(HttpStatusCode.Forbidden, null, await DecideAsync(ofOne, far, "reject"));
        Is(HttpStatusCode.OK, null, await DecideAsync(second, far));

        var near = await AskAsync(await PersonAsync("tenant_admin", _first));
        Is(HttpStatusCode.OK, null, await DecideAsync(ofOne, near));
    }

    /// <summary>X2 (review point R-3774): a waiting change of an account is decided by whoever may see the person, also when the account holds no role any more.</summary>
    [Trait("Requirement", "FR-ADM-USR-01")]
    [Fact]
    public async Task X2_R3774_FR_ADM_USR_01_a_waiting_change_of_address_is_decided_by_whoever_sees_the_person()
    {
        var other = await SecondCompanyAsync();
        var (all, second) = (await AdminAsync(), await AdminAsync());
        var ofOne = await PersonAsync("tenant_admin", _first);
        await using var owner = await _h.OwnerAsync(_code, Ct);
        async Task<Answer> AskedAsync(Guid company)
        {
            var person = await PersonAsync("tenant_admin", company);
            await AccessHarness.ExecAsync(owner, "update iam.users set default_company_id = $2 where id = $1", Ct, person, company);
            var held = await _h.PostAsync(all, $"/api/iam/users/{person}/email", new { email = "n" + Guid.NewGuid().ToString("N")[..9] + "@access.test", reason = "new address" }, Ct, _code);
            Is(HttpStatusCode.Accepted, null, held);
            await AccessHarness.ExecAsync(owner, "delete from iam.user_roles where user_id = $1", Ct, person);
            return held;
        }

        async Task<bool> ListedAsync(Answer held) =>
            (await _h.GetAsync(ofOne, "/api/iam/maker-checker-requests/pending", Ct, _code)).Body.Contains(held.Json.GetProperty("requestId").GetString()!, StringComparison.Ordinal);

        var (far, near) = (await AskedAsync(other), await AskedAsync(_first));
        Assert.Equal((false, true), (await ListedAsync(far), await ListedAsync(near)));
        Is(HttpStatusCode.Forbidden, null, await DecideAsync(ofOne, far));
        Is(HttpStatusCode.Forbidden, null, await DecideAsync(ofOne, far, "reject"));
        Is(HttpStatusCode.OK, null, await DecideAsync(ofOne, near));
        Is(HttpStatusCode.OK, null, await DecideAsync(second, far));
    }

    // ------------------------------------------------------------------ S1.94b: the last day of an account

    [Fact]
    public async Task S194b_R3111_FR_ADM_USR_03_the_last_day_follows_the_account_rule_and_never_ends_the_last_administrator()
    {
        const string own = "errors.user.own_access_date", ended = "errors.user.access_ended";
        var other = await SecondCompanyAsync();
        var (all, second) = (await AdminAsync(), await AdminAsync());
        var ofOne = await PersonAsync("tenant_admin", _first);
        await using var owner = await _h.OwnerAsync(_code, Ct);
        var today = await AccessHarness.ScalarAsync<DateOnly>(owner, "select ($1::timestamptz at time zone 'Asia/Karachi')::date", Ct, _h.Clock.UtcNow);
        async Task<Answer> UntilAsync(Guid by, Guid user, DateOnly? day)
        {
            var now = (await _h.GetAsync(all, $"/api/iam/users/{user}", Ct, _code)).Json;
            string? Of(string name) => now.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return await _h.PutAsync(by, $"/api/iam/users/{user}", new
            {
                username = Of("username"), email = Of("email"), displayName = Of("displayName"), defaultCompanyId = Of("defaultCompanyId"), language = Of("language"), timeZone = Of("timeZone"),
                employeeRef = Of("employeeRef"), accessValidTo = day, rowVersion = now.GetProperty("rowVersion").GetInt64(),
            }, Ct, _code);
        }

        // Who may: as for the name to sign in with. A day in the past ends the account at once; a later one opens it again.
        // Somebody of both companies is seen and refused with the reason; whoever belongs to the other company only is not found (X2, R-3345).
        var (ordinary, far) = (await PersonAsync("employee", null), await PersonAsync("hr_admin", other));
        Is(HttpStatusCode.NotFound, null, await UntilAsync(ofOne, far, today.AddDays(5)));
        await GiveAsync(far, "employee", _first);
        Is(HttpStatusCode.OK, null, await UntilAsync(ofOne, ordinary, today));
        Is(HttpStatusCode.OK, null, await UntilAsync(ofOne, ordinary, today.AddDays(-1)));
        async Task<bool> EndedAsync() => (await _h.GetAsync(all, $"/api/iam/users/{ordinary}/access", Ct, _code)).Json.GetProperty("accessEnded").GetBoolean();
        Assert.Equal((HttpStatusCode.Unauthorized, true), ((await _h.GetAsync(ordinary, "/api/kernel/me", Ct, _code)).Status, await EndedAsync()));
        Is(HttpStatusCode.OK, null, await UntilAsync(ofOne, ordinary, today));
        Assert.Equal((HttpStatusCode.OK, false), ((await _h.GetAsync(ordinary, "/api/kernel/me", Ct, _code)).Status, await EndedAsync()));
        Is(HttpStatusCode.Forbidden, NotCovered, await UntilAsync(ofOne, far, today.AddDays(5)));
        Is(HttpStatusCode.OK, null, await UntilAsync(all, far, today.AddDays(5)));
        Is(HttpStatusCode.Forbidden, NotCovered, await UntilAsync(ofOne, far, null));

        // An administrator may get a last day while another one stays; then the one who stays gets none, is not disabled and keeps the role, whoever administers one company.
        Is(HttpStatusCode.OK, null, await UntilAsync(all, second, today.AddDays(30)));
        Is(HttpStatusCode.BadRequest, LastAdmin, await UntilAsync(second, all, today.AddDays(60)));
        Is(HttpStatusCode.BadRequest, LastAdmin, await StatusAsync(second, all));
        Is(HttpStatusCode.OK, null, await UntilAsync(all, second, today.AddDays(10)));

        // Nobody postpones or removes their own end; shortening it is no gain.
        Is(HttpStatusCode.Forbidden, own, await UntilAsync(second, second, today.AddDays(90)));
        Is(HttpStatusCode.Forbidden, own, await UntilAsync(second, second, null));
        Is(HttpStatusCode.OK, null, await UntilAsync(second, second, today.AddDays(9)));

        // An account whose last day is over is opened again only with a later date.
        await AccessHarness.ExecAsync(owner, "update iam.users set status = 'disabled', access_valid_to = $2 where id = $1", Ct, ordinary, today.AddDays(-1));
        Is(HttpStatusCode.BadRequest, ended, await StatusAsync(all, ordinary, "active"));
        Is(HttpStatusCode.OK, null, await UntilAsync(all, ordinary, today.AddDays(1)));
        Is(HttpStatusCode.NoContent, null, await StatusAsync(all, ordinary, "active"));

        // Upgrade: what migrate names. The first administrator has none, so the customer is not without one until that date is set by hand in the database.
        async Task<AccessSetupResult> SetupAsync() => await AccessSetup.EnsureAsync(owner, null, fx.Migrations.AccessFolders(["hrm"]), _h.Clock.UtcNow, Ct);
        Assert.Empty((await SetupAsync()).AccountsPastTheirLastDay);
        await AccessHarness.ExecAsync(owner, "update iam.users set access_valid_to = $2 where id = any($1)", Ct, new[] { ordinary, second }, today.AddDays(-1));
        var named = await SetupAsync();
        Assert.Equal(2, named.AccountsPastTheirLastDay.Count);
        Assert.All(named.AccountsPastTheirLastDay, n => Assert.EndsWith($"({today.AddDays(-1):yyyy-MM-dd})", n, StringComparison.Ordinal));
        Assert.False(named.AllAdministratorsEnded);
        Assert.False(named.NoAdministratorStays); // the first administrator has no date

        // R-3182: no administrator without a date is left, while all of them still work: named before the first of these days, not after it. An administrator of one company does not stand in for all.
        async Task DatesAsync(DateOnly? ofAll, DateOnly? ofOneCompany)
        {
            await AccessHarness.ExecAsync(owner, "update iam.users set access_valid_to = $2 where id = any($1)", Ct, new[] { all, second }, ofAll);
            await AccessHarness.ExecAsync(owner, "update iam.users set access_valid_to = $2 where id = $1", Ct, ofOne, ofOneCompany);
        }

        foreach (var forOne in new DateOnly?[] { today.AddDays(20), null })
        {
            await DatesAsync(today.AddDays(20), forOne);
            var soon = await SetupAsync();
            Assert.Equal((true, false), (soon.NoAdministratorStays, soon.AllAdministratorsEnded));
        }

        await DatesAsync(null, today.AddDays(20));
        Assert.False((await SetupAsync()).NoAdministratorStays);
        await DatesAsync(today.AddDays(-1), null);
        await AccessHarness.ExecAsync(owner, "update iam.users set access_valid_to = $2 where id = any($1)", Ct, new[] { all, ofOne }, today.AddDays(-1));
        Assert.True((await SetupAsync()).AllAdministratorsEnded);

        // The daily job disables them all but the last administrator of all companies, and says so.
        await using var jobs = await Jobs.JobRig.ForExistingAsync(fx, _code, _h.Clock, Ct);
        await jobs.QueueAsync("kernel.account_end", ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.users where id = any($1) and status = 'active'", Ct, (object)new[] { all, second }));
        Assert.Equal(2L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.users where id = any($1) and status = 'disabled'", Ct, (object)new[] { ordinary, ofOne }));
        Assert.Equal(3L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.outbox_messages where event_type = 'iam.user_status_changed' and payload->>'reason' = 'access_end_date'", Ct));
    }

    // ------------------------------------------------------------------ R-2983: views shared with a role

    [Fact]
    public async Task S194_R2983_FR_ADM_NAV_02_a_view_is_shared_with_a_role_only_by_a_right_for_all_companies()
    {
        await SecondCompanyAsync();
        var (all, ofOne) = (await AdminAsync(), await PersonAsync("tenant_admin", _first));
        var role = await _h.RoleIdAsync("business_user", Ct, _code);
        Task<Answer> SaveAsync(Guid by, Guid? with) => _h.PostAsync(by, "/api/cfg/saved-views", new
        {
            listKey = "org.branches", name = "V" + Guid.NewGuid().ToString("N")[..8], roleId = with, definition = new { search = "khi", sort = "code", filters = new { isActive = true }, columns = new[] { new { field = "code", width = 120 } } },
        }, Ct, _code);

        Is(HttpStatusCode.Forbidden, AllCompanies, await SaveAsync(ofOne, role));
        Is(HttpStatusCode.Created, null, await SaveAsync(ofOne, null));
        Is(HttpStatusCode.Created, null, await SaveAsync(all, role));
    }
}
