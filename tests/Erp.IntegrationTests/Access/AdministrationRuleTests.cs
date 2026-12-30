#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// Slice X2 (CR-249, R-3341 to R-3345; FR-KRN-IAM-12, -14, FR-ADM-USR-01, FR-ADM-OPS-04, GHR-06, BR-14) with the real access engine and the shipped roles: one's own notices, confidential messages in the
/// message log, a session ends with the account, loosening a security setting of the whole customer, and whose accounts the administrator of one company sees.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class AdministrationRuleTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset(); // the clock is shared with the classes that run after this one
        return ValueTask.CompletedTask;
    }

    private Task<string> NameAsync(Guid user) => _h.ScalarAsync<string>("select username from iam.users where id = $1", Ct, user);

    // ------------------------------------------------------------------ R-3341

    private async Task<Guid> NoticeAsync(Guid user, string title)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into ntf.in_app_items (id, user_id, event_code, title, body, event_group, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'workflow.task_assigned', $3, 'Body', 'approvals', $4, $2, $4, $2)
            """, Ct, id, user, title, _h.Clock.UtcNow);
        return id;
    }

    [Trait("Requirement", "GHR-06")]
    [Theory]
    [InlineData("tenant_admin")]
    [InlineData("auditor")]
    [InlineData("system_admin")]
    public async Task X2_R3341_everybody_reads_their_own_notices_only(string role)
    {
        const string Items = "/api/ntf/in-app-items";
        var reader = await _h.UserAsync(Ct, null, role);
        var other = await _h.UserAsync(Ct, null, "business_user");
        var (mark, own) = ("Theirs " + Guid.NewGuid().ToString("N"), "Mine " + Guid.NewGuid().ToString("N"));
        var theirs = await NoticeAsync(other, mark);
        var mine = await NoticeAsync(reader, own);
        var list = await _h.GetAsync(reader, $"{Items}?limit=200", Ct);
        Assert.DoesNotContain(theirs.ToString(), list.Body, StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.GetAsync(reader, $"{Items}/{theirs}", Ct)).Status);
        if (list.Status == HttpStatusCode.OK)
        {
            Assert.Contains(mine.ToString(), list.Body, StringComparison.Ordinal);
            Assert.All(list.Json.GetProperty("items").EnumerateArray(), i => Assert.Equal(reader, i.GetProperty("userId").GetGuid()));
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(reader, $"{Items}/{mine}", Ct)).Status);
        }

        if ((await _h.GetAsync(reader, "/api/ntf/centre/items", Ct)) is { Status: HttpStatusCode.OK } centre)
        {
            Assert.Contains(own, centre.Body, StringComparison.Ordinal);
        }
    }

    private async Task<Guid> MessageAsync(Guid user, string recipient, string eventCode, bool marked, string number = "CASE-2026-000042")
    {
        var id = Guid.CreateVersion7();
        var payload = new Dictionary<string, object?> { ["subject"] = number + " needs you", ["body"] = "Open " + number, ["link"] = marked ? "/cases/42" : "/approvals", ["language"] = "en" };
        if (marked)
        {
            payload["confidential"] = true;
        }

        await _h.ExecAsync("""
            insert into ntf.outbound_messages (id, created_at, channel, recipient, payload, attempts, status, error, user_id, event_code, company_id, created_by, updated_at, updated_by)
            values ($1, $2, 'email', $3, $4::jsonb, 1, 'failed', '550 ' || $3, $5, $6, null, $7, $2, $7)
            """, Ct, id, _h.Clock.UtcNow, recipient, JsonSerializer.Serialize(payload), user, eventCode, BaselineSeed.SystemUserId);
        return id;
    }

    /// <summary>The message log says that a confidential message was sent or not, and never to whom, about what or with which link; the plain list, record and export leave it out.</summary>
    [Trait("Requirement", "FR-ADM-OPS-04")]
    [Theory]
    [InlineData("tenant_admin", "hrm.case.attention")]
    [InlineData("tenant_admin", "workflow.task_assigned")]
    [InlineData("system_admin", "hrm.case.attention_sensitive")]
    [InlineData("auditor", "hrm.case.deadline_passed")]
    public async Task X2_R3341_a_confidential_message_shows_neither_recipient_nor_number_nor_link(string role, string eventCode)
    {
        const string Log = "/api/ntf/deliveries";
        var reader = await _h.UserAsync(Ct, null, role);
        var member = await _h.UserAsync(Ct, null, "business_user");
        var recipient = $"r{Guid.NewGuid():N}@mail.test";
        var id = await MessageAsync(member, recipient, eventCode, marked: true);
        var list = await _h.GetAsync(reader, $"{Log}?limit=200", Ct);
        string[] never = [recipient, "CASE-2026-000042", "/cases/42", member.ToString()];
        void Silent(Answer answer) => Assert.All(never, n => Assert.DoesNotContain(n, answer.Body, StringComparison.Ordinal));
        Silent(list);
        if (list.Status == HttpStatusCode.OK)
        {
            var row = list.Json.EnumerateArray().Single(m => m.GetProperty("id").GetGuid() == id);
            Assert.True(row.GetProperty("confidential").GetBoolean());
            Assert.Equal("failed", row.GetProperty("status").GetString());
            var detail = await _h.GetAsync(reader, $"{Log}/{id}", Ct);
            Assert.Equal(HttpStatusCode.OK, detail.Status);
            Silent(detail);
        }

        // A filter by person or address never says that such a message is theirs, and sending it again says no more.
        foreach (var filter in new[] { $"userId={member}", $"recipient={Uri.EscapeDataString(recipient)}" })
        {
            Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(reader, $"{Log}?{filter}", Ct)).Body, StringComparison.Ordinal);
        }

        Silent(await _h.PostAsync(reader, $"{Log}/{id}/resend", null, Ct));
        var plain = await _h.GetAsync(reader, "/api/ntf/outbound-messages?limit=200", Ct);
        Assert.DoesNotContain(id.ToString(), plain.Body, StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.GetAsync(reader, $"/api/ntf/outbound-messages/{id}", Ct)).Status);
    }

    /// <summary>The change log names nobody beside a notice of a confidential matter, whatever the age of the entry.</summary>
    [Fact]
    public async Task X2_R3341_the_change_log_lists_no_person_of_a_confidential_notice()
    {
        var (reader, member) = (await _h.UserAsync(Ct, null, "tenant_admin"), await _h.UserAsync(Ct));
        async Task<Guid> EntryAsync(string eventCode)
        {
            var entity = Guid.CreateVersion7();
            var changes = JsonSerializer.Serialize(new object[] { new { field = "status", before = (string?)"queued", after = "sent" }, new { field = "event_code", before = (string?)null, after = eventCode }, new { field = "user_id", before = (string?)null, after = member.ToString() } });
            await using var c = await _h.OwnerAsync(null, Ct);
            await AccessHarness.ExecAsync(c, """
                select aud.append_changes(jsonb_build_array(jsonb_build_object('id', $1::uuid, 'occurred_at', $2::timestamptz, 'actor_user_id', $3::uuid, 'actor_kind', 'system', 'entity_type', 'ntf.outbound_messages',
                    'entity_id', $4::uuid, 'action', 'update', 'source', 'job', 'created_by', $3::uuid, 'changes', $5::jsonb)))
                """, Ct, Guid.CreateVersion7(), _h.Clock.UtcNow, BaselineSeed.SystemUserId, entity, changes);
            return entity;
        }

        var (hidden, shown) = (await EntryAsync("hrm.case.attention"), await EntryAsync("workflow.task_assigned"));
        foreach (var (entity, listed) in new[] { (hidden, false), (shown, true) })
        {
            var answer = await _h.GetAsync(reader, $"/api/aud/changes?entityType=ntf.outbound_messages&entityId={entity}", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            Assert.Equal(listed, answer.Body.Contains(entity.ToString(), StringComparison.Ordinal));
        }
    }

    // ------------------------------------------------------------------ R-3342

    [Trait("Requirement", "FR-KRN-IAM-04")]
    [Theory]
    [InlineData("locked")]
    [InlineData("disabled")]
    public async Task X2_R3342_an_open_session_ends_with_the_account_at_the_next_request(string status)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var person = await _h.UserAsync(Ct, null, "tenant_admin");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(person, "/api/kernel/me", Ct)).Status);
        var changed = await _h.PostAsync(admin, $"/api/iam/users/{person}/status", new { status, reason = "ends today" }, Ct);
        Assert.True((int)changed.Status is >= 200 and < 300, changed.Body);
        foreach (var path in new[] { "/api/kernel/me", "/api/iam/user-overview", "/api/org/companies" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await _h.GetAsync(person, path, Ct)).Status);
        }
    }

    [Fact]
    public async Task X2_R3342_a_revoked_session_answers_no_further_request()
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var person = await _h.UserAsync(Ct, null, "business_user");
        var (session, now) = (Guid.CreateVersion7(), _h.Clock.UtcNow);
        await _h.ExecAsync("insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, created_at, created_by) values ($1, $2, $3, $3, $4, $5, $3, $2)", Ct,
            session, person, now, now.AddHours(8), "r-" + Guid.NewGuid().ToString("N"));
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), fx.SessionToken(_h.Code, person, session));
        async Task<HttpStatusCode> StatusAsync()
        {
            using var answer = await client.GetAsync(new Uri("/api/kernel/me", UriKind.Relative), Ct);
            return answer.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await StatusAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PostAsync(admin, $"/api/iam/users/{person}/sessions/{session}/revoke", new { reason = "lost" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync());
    }

    // ------------------------------------------------------------------ R-3343

    /// <summary>Loosening waits for a second administrator, tightening is in force at once; whoever administers one company changes neither.</summary>
    [Trait("Requirement", "FR-KRN-IAM-14")]
    [Fact]
    public async Task X2_R3343_a_security_setting_of_the_customer_loosens_with_a_second_administrator()
    {
        const string Threshold = "/api/iam/settings/iam.lockout.threshold";
        var code = await _h.ProvisionAsync("sf", Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        await AccessHarness.ExecAsync(owner, "update iam.users set status = 'active' where not is_system", Ct);
        var only = await AccessHarness.ScalarAsync<Guid>(owner, "select u.id from iam.users u where not u.is_system", Ct);
        Task<string> StoredAsync() => AccessHarness.ScalarAsync<string>(owner, "select value::text from cfg.setting_values where setting_key = 'iam.lockout.threshold' and layer = 'tenant'", Ct);
        Task<Answer> SetAsync(Guid by, int value) => _h.PutAsync(by, Threshold, new { value, reason = "office policy" }, Ct, code);

        // The only administrator of a small customer decides alone; somebody with less than the right to approve never does.
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(only, 9)).Status);
        var company = await _h.UserAsync(Ct, code, "company_admin");
        var waits = await SetAsync(company, 10);
        Assert.True(waits.Status == HttpStatusCode.Accepted, waits.Body);
        Assert.Equal("9", await StoredAsync());

        // Tightening is immediate for both.
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(company, 6)).Status);
        Assert.Equal("6", await StoredAsync());

        var second = await _h.UserAsync(Ct, code, "tenant_admin");
        var held = await SetAsync(second, 8);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        Assert.Equal("6", await StoredAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct, code)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(company, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "no right" }, Ct, code)).Status);
        var approved = await _h.PostAsync(only, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct, code);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("8", await StoredAsync());
    }

    /// <summary>The page of all settings follows the same rule for the security settings of other areas.</summary>
    [Fact]
    public async Task X2_R3343_the_settings_page_follows_the_same_rule()
    {
        var (maker, checker) = (await _h.UserAsync(Ct, null, "tenant_admin"), await _h.UserAsync(Ct, null, "tenant_admin"));
        Task<Answer> SetAsync(int value) => _h.PutAsync(maker, "/api/cfg/settings/itg.mobile.max_offline_hours", new { layer = "tenant", scopeId = (Guid?)null, value, reason = "test" }, Ct);
        Task<string> StoredAsync() => _h.ScalarAsync<string>("select coalesce((select value::text from cfg.setting_values where setting_key = 'itg.mobile.max_offline_hours' and layer = 'tenant'), '0')", Ct);
        var before = await StoredAsync();
        var longer = await SetAsync(72); // 0 keeps offline work off, so any number of hours loosens it
        Assert.True(longer.Status == HttpStatusCode.Accepted, longer.Body);
        Assert.Equal(before, await StoredAsync());
        var approved = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{longer.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("72", await StoredAsync());
        foreach (var shorter in new[] { 48, 0 })
        {
            var tighter = await SetAsync(shorter);
            Assert.True(tighter.Status == HttpStatusCode.OK, tighter.Body);
            Assert.Equal(shorter.ToString(System.Globalization.CultureInfo.InvariantCulture), await StoredAsync());
        }
    }

    // ------------------------------------------------------------------ R-3345

    /// <summary>
    /// The administrator of one company sees the accounts of its people. Somebody of another company is found by the whole user name only, with no more than the name, and can then be given a role for
    /// the own company; from then on they are one of its people.
    /// </summary>
    [Trait("Requirement", "FR-ADM-USR-01")]
    [Theory]
    [InlineData("company_admin")]
    [InlineData("tenant_admin")]
    public async Task X2_R3345_the_administrator_of_one_company_sees_its_people_and_can_give_a_shared_person_a_role(string role)
    {
        var (mine, other) = (await _h.CompanyAsync(Ct), await _h.CompanyAsync(Ct));
        var admin = await _h.UserAsync(Ct);
        await _h.AssignAsync(admin, await _h.RoleIdAsync(role, Ct), mine, _h.Today.AddDays(-1), null, Ct);
        var business = await _h.RoleIdAsync("business_user", Ct);
        async Task<Guid> OfAsync(Guid? company, bool byDefault)
        {
            var user = await _h.UserAsync(Ct);
            if (byDefault)
            {
                await _h.ExecAsync("update iam.users set default_company_id = $2 where id = $1", Ct, user, company);
            }
            else
            {
                await _h.AssignAsync(user, business, company, _h.Today.AddDays(-1), null, Ct);
            }

            return user;
        }

        var (here, hereToo, elsewhere, elsewhereToo) = (await OfAsync(mine, false), await OfAsync(mine, true), await OfAsync(other, false), await OfAsync(other, true));
        await _h.AssignAsync(elsewhereToo, business, null, _h.Today.AddDays(-1), null, Ct); // an ordinary role for all companies does not place a person of another company here
        var fresh = await _h.UserAsync(Ct); // neither a company nor a role yet
        async Task<List<Guid>> FindAsync(string path, string search) =>
            [.. ((await _h.GetAsync(admin, $"{path}?search={search}", Ct)).Json is var j && j.ValueKind == JsonValueKind.Array ? j : j.GetProperty("items")).EnumerateArray().Select(u => u.GetProperty("id").GetGuid())];
        foreach (var path in new[] { "/api/iam/user-overview", "/api/iam/people-lookup" })
        {
            foreach (var user in new[] { here, hereToo, fresh, admin })
            {
                Assert.Contains(user, await FindAsync(path, (await NameAsync(user))[..12]));
            }

            foreach (var user in new[] { elsewhere, elsewhereToo })
            {
                var name = await NameAsync(user);
                Assert.DoesNotContain(user, await FindAsync(path, name[..12]));
                Assert.Equal([user], await FindAsync(path, name.ToUpperInvariant()));
            }
        }

        // The plain list, the record, its access and its sessions follow; the found person shows a name and nothing of their roles.
        foreach (var path in new[] { "/api/iam/users/{0}", "/api/iam/users/{0}/access", "/api/iam/users/{0}/sessions" })
        {
            Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(admin, path.Replace("{0}", here.ToString(), StringComparison.Ordinal), Ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(admin, path.Replace("{0}", elsewhere.ToString(), StringComparison.Ordinal), Ct)).Status);
        }

        Assert.DoesNotContain(elsewhere.ToString(), (await _h.GetAsync(admin, "/api/iam/users?limit=200", Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain(elsewhere.ToString(), (await _h.GetAsync(admin, "/api/iam/user-roles?limit=200", Ct)).Body, StringComparison.Ordinal);
        var row = (await _h.GetAsync(admin, $"/api/iam/user-overview?search={await NameAsync(elsewhere)}", Ct)).Json.GetProperty("items")[0];
        Assert.True(row.GetProperty("ofAnotherCompany").GetBoolean());
        Assert.Equal(0, row.GetProperty("roles").GetArrayLength());
        Assert.Equal(0, row.GetProperty("companyIds").GetArrayLength());

        var given = await _h.PostAsync(admin, "/api/iam/user-roles", new { userId = elsewhere, roleId = await _h.RoleAsync(Ct, ["org.companies.read"], [("*", "all")]), companyId = mine, reason = "works here too" }, Ct);
        Assert.True((int)given.Status is >= 200 and < 300, given.Body);
        Assert.Contains(elsewhere, await FindAsync("/api/iam/user-overview", (await NameAsync(elsewhere))[..12]));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(admin, $"/api/iam/users/{elsewhere}", Ct)).Status);
    }

    [Fact]
    public async Task X2_R3345_an_administrator_of_one_company_adds_a_user_and_an_administrator_of_all_sees_everybody()
    {
        var mine = await _h.CompanyAsync(Ct);
        var admin = await _h.UserAsync(Ct);
        await _h.AssignAsync(admin, await _h.RoleIdAsync("company_admin", Ct), mine, _h.Today.AddDays(-1), null, Ct);
        var name = "new" + Guid.NewGuid().ToString("N")[..12];
        var made = await _h.PostAsync(admin, "/api/iam/users", new { username = name, email = name + "@access.test", displayName = "New Person", defaultCompanyId = mine, language = "en", timeZone = "Asia/Karachi" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        Assert.Equal("New Person", made.Json.GetProperty("displayName").GetString());
        var id = made.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(admin, $"/api/iam/users/{id}", Ct)).Status);

        var all = await _h.UserAsync(Ct, null, "tenant_admin");
        Assert.Contains(id.ToString(), (await _h.GetAsync(all, $"/api/iam/user-overview?search={name[..10]}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(all, $"/api/iam/users/{id}/access", Ct)).Status);
    }
}
