#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>The points of the review of slice X2 (R-3770 to R-3779) with the shipped roles.</summary>
public sealed partial class AdministrationRuleTests
{
    private const string Threshold = "/api/iam/settings/iam.lockout.threshold";

    /// <summary>A customer of its own with two administrators and a threshold that is stricter than the product's.</summary>
    private async Task<(string Code, Guid First, Guid Second)> TwoAdministratorsAsync(string prefix)
    {
        var code = await _h.ProvisionAsync(prefix, Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        await AccessHarness.ExecAsync(owner, "update iam.users set status = 'active' where not is_system", Ct);
        var first = await AccessHarness.ScalarAsync<Guid>(owner, "select u.id from iam.users u where not u.is_system", Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(first, Threshold, new { value = 4, reason = "stricter" }, Ct, code)).Status);
        return (code, first, await _h.UserAsync(Ct, code, "tenant_admin"));
    }

    /// <summary>R-3773: a second administrator whose account, role or last day ended a short while ago still counts: the change waits. After the waiting time of a request the other one decides alone.</summary>
    [Trait("Requirement", "FR-KRN-IAM-14")]
    [Theory]
    [InlineData("locked")]
    [InlineData("disabled")]
    [InlineData("role")]
    [InlineData("last_day")]
    public async Task X2_R3773_the_second_administrator_is_asked_for_with_the_waiting_time_in_view(string ended)
    {
        var (code, first, second) = await TwoAdministratorsAsync("sa" + ended[..2]);
        await using var owner = await _h.OwnerAsync(code, Ct);
        _h.Clock.Advance(TimeSpan.FromSeconds(1));
        var now = _h.Clock.UtcNow;
        switch (ended)
        {
            case "role":
                // Through the page the end of an administrator's role waits for that very administrator; here it has ended.
                var role = await AccessHarness.ScalarAsync<Guid>(owner, "select id from iam.user_roles where user_id = $1", Ct, second);
                Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(first, $"/api/iam/user-roles/{role}/end", new { reason = "other work" }, Ct, code)).Status);
                await AccessHarness.ExecAsync(owner, "update iam.user_roles set valid_to = valid_from + 1, updated_at = $2 where id = $1", Ct, role, now);
                break;
            case "last_day":
                var user = (await _h.GetAsync(first, $"/api/iam/users/{second}", Ct, code)).Json;
                string? Of(string name) => user.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
                var dated = await _h.PutAsync(first, $"/api/iam/users/{second}", new
                {
                    username = Of("username"), email = Of("email"), displayName = Of("displayName"), defaultCompanyId = Of("defaultCompanyId"), language = Of("language"), timeZone = Of("timeZone"), employeeRef = Of("employeeRef"),
                    accessValidTo = _h.Today.AddDays(-400), rowVersion = user.GetProperty("rowVersion").GetInt64(),
                }, Ct, code);
                Assert.True((int)dated.Status is >= 200 and < 300, dated.Body);
                break;
            default:
                var closed = await _h.PostAsync(first, $"/api/iam/users/{second}/status", new { status = ended, reason = "on leave" }, Ct, code);
                Assert.True((int)closed.Status is >= 200 and < 300, closed.Body);
                Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from ntf.outbound_messages where user_id = $1 and event_code = 'identity.account_closed' and status = 'queued'", Ct, second));
                break;
        }

        Task<Answer> LoosenAsync(int value) => _h.PutAsync(first, Threshold, new { value, reason = "office policy" }, Ct, code);
        Task<string> StoredAsync() => AccessHarness.ScalarAsync<string>(owner, "select value::text from cfg.setting_values where setting_key = 'iam.lockout.threshold' and layer = 'tenant'", Ct);
        var held = await LoosenAsync(8);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal("4", await StoredAsync());
        _h.Clock.Advance(now.AddDays(6) - _h.Clock.UtcNow);
        Assert.Equal(HttpStatusCode.Accepted, (await LoosenAsync(9)).Status);
        _h.Clock.Advance(TimeSpan.FromDays(2));
        var alone = await LoosenAsync(8);
        Assert.True(alone.Status == HttpStatusCode.OK, alone.Body);
        Assert.Equal("8", await StoredAsync());
    }

    /// <summary>An ordinary person whose account is closed gets no such notice, and never counts as an administrator.</summary>
    [Fact]
    public async Task X2_R3773_an_ordinary_account_that_is_closed_changes_nothing()
    {
        var (code, first, second) = await TwoAdministratorsAsync("sb");
        await using var owner = await _h.OwnerAsync(code, Ct);
        await AccessHarness.ExecAsync(owner, "delete from iam.user_roles where user_id = $1", Ct, second);
        var ordinary = await _h.UserAsync(Ct, code, "business_user");
        Assert.True((int)(await _h.PostAsync(first, $"/api/iam/users/{ordinary}/status", new { status = "disabled", reason = "left" }, Ct, code)).Status is >= 200 and < 300);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from ntf.outbound_messages where event_code = 'identity.account_closed'", Ct));
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(first, Threshold, new { value = 8, reason = "office policy" }, Ct, code)).Status);
    }

    private async Task<(Guid Admin, Guid Here, Guid Elsewhere, Guid Other)> TwoCompaniesAsync(string role)
    {
        var (mine, other) = (await _h.CompanyAsync(Ct), await _h.CompanyAsync(Ct));
        var admin = await _h.UserAsync(Ct);
        await _h.AssignAsync(admin, await _h.RoleIdAsync(role, Ct), mine, _h.Today.AddDays(-1), null, Ct);
        var (here, elsewhere) = (await _h.UserAsync(Ct, null, "business_user"), await _h.UserAsync(Ct, null, "business_user"));
        await _h.ExecAsync("update iam.users set default_company_id = $2 where id = $1", Ct, here, mine);
        await _h.ExecAsync("update iam.users set default_company_id = $2 where id = $1", Ct, elsewhere, other);
        return (admin, here, elsewhere, other);
    }

    private async Task<(Guid Session, Guid Browser)> SignedInAsync(Guid person, int minutes = 480)
    {
        var (session, browser, now) = (Guid.CreateVersion7(), Guid.CreateVersion7(), _h.Clock.UtcNow);
        await _h.ExecAsync("insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, created_at, created_by) values ($1, $2, $3, $3, $4, $5, $3, $2)", Ct,
            session, person, now, now.AddMinutes(minutes), "r-" + Guid.NewGuid().ToString("N"));
        await _h.ExecAsync("insert into iam.trusted_devices (id, user_id, token_hash, label, expires_at, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, 'Browser', $4, $5, $2, $5, $2)", Ct,
            browser, person, "t-" + Guid.NewGuid().ToString("N"), now.AddDays(20), now);
        return (session, browser);
    }

    /// <summary>R-3774, R-3779: whoever administers one company works on its people; for them there is no person of another company, whatever they want to do.</summary>
    [Trait("Requirement", "FR-ADM-USR-01")]
    [Theory]
    [InlineData("company_admin")]
    [InlineData("tenant_admin")]
    public async Task X2_R3345_every_action_on_an_account_is_for_the_people_of_the_own_company(string role)
    {
        var (admin, here, elsewhere, _) = await TwoCompaniesAsync(role);
        async Task<List<HttpStatusCode>> AllAsync(Guid person)
        {
            var (session, browser) = await SignedInAsync(person);
            var answers = new List<HttpStatusCode>();
            foreach (var (path, body) in new (string, object)[]
            {
                ($"sessions/{session}/revoke", new { reason = "test" }), ($"trusted-devices/{browser}/remove", new { reason = "test" }), ("force-password-change", new { reason = "test" }),
                ("reset-mfa", new { reason = "test" }), ("revoke-sessions", new { reason = "test" }), ("password-reset-link", new { reason = "test" }), ("invitation", new { }),
                ("email", new { email = "n" + Guid.NewGuid().ToString("N")[..12] + "@access.test", reason = "test" }), ("unlock", new { reason = "test" }), ("status", new { status = "locked", reason = "test" }),
            })
            {
                var answer = await _h.PostAsync(admin, $"/api/iam/users/{person}/{path}", body, Ct);
                Assert.False(answer.Status is HttpStatusCode.MethodNotAllowed or HttpStatusCode.InternalServerError, path + " " + answer.Status + answer.Body);
                answers.Add(answer.Status);
            }

            return answers;
        }

        var before = await _h.ScalarAsync<string>("select (u.email || u.status || u.row_version) from iam.users u where id = $1", Ct, elsewhere);
        Assert.All(await AllAsync(elsewhere), s => Assert.True(s == HttpStatusCode.NotFound || (s == HttpStatusCode.Forbidden && role == "company_admin"), s.ToString()));
        Assert.Equal(before, await _h.ScalarAsync<string>("select (u.email || u.status || u.row_version) from iam.users u where id = $1", Ct, elsewhere));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select (select count(*) from iam.sessions where user_id = $1 and revoked_at is null) + (select count(*) from iam.trusted_devices where user_id = $1 and revoked_at is null)", Ct, elsewhere));
        Assert.DoesNotContain(HttpStatusCode.NotFound, await AllAsync(here));
    }

    /// <summary>R-3777: the row found by the whole name answers the search and no other filter.</summary>
    [Trait("Requirement", "FR-ADM-USR-01")]
    [Fact]
    public async Task X2_R3777_a_person_found_by_the_whole_name_matches_no_filter_but_the_search()
    {
        var (admin, here, elsewhere, other) = await TwoCompaniesAsync("tenant_admin");
        var business = await _h.RoleIdAsync("business_user", Ct);
        async Task<int> FoundAsync(Guid person, string filter) =>
            (await _h.GetAsync(admin, $"/api/iam/user-overview?search={await NameAsync(person)}{filter}", Ct)).Json.GetProperty("items").GetArrayLength();
        Assert.Equal(1, await FoundAsync(elsewhere, string.Empty));
        string[] filters = ["&status=active", $"&roleId={business}", "&mfa=false"];
        foreach (var filter in filters.Append($"&companyId={other}"))
        {
            Assert.Equal(0, await FoundAsync(elsewhere, filter));
        }

        Assert.All(await Task.WhenAll(filters.Select(f => FoundAsync(here, f))), n => Assert.Equal(1, n));
    }

    /// <summary>R-3779: a group shows the administrator of one company the members of that company.</summary>
    [Trait("Requirement", "FR-ADM-USR-01")]
    [Fact]
    public async Task X2_R3345_the_members_of_a_group_are_named_for_the_own_company()
    {
        var (admin, here, elsewhere, _) = await TwoCompaniesAsync("tenant_admin");
        var all = await _h.UserAsync(Ct, null, "tenant_admin");
        var group = (await _h.PostAsync(all, "/api/iam/user-groups", new { code = "g" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Group", ur = "گروپ" }, reason = "test" }, Ct)).Json.GetProperty("id").GetGuid();
        foreach (var person in new[] { here, elsewhere })
        {
            Assert.True((int)(await _h.PostAsync(all, $"/api/iam/user-groups/{group}/members", new { userId = person, reason = "test" }, Ct)).Status is >= 200 and < 300);
        }

        async Task<List<Guid>> MembersAsync(Guid reader)
        {
            var answer = await _h.GetAsync(reader, $"/api/iam/user-groups/{group}/detail", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return [.. answer.Json.GetProperty("members").EnumerateArray().Select(m => m.EnumerateObject().First(p => p.Name is "id" or "userId").Value.GetGuid()).Order()];
        }

        Assert.Equal(new[] { here, elsewhere }.Order(), await MembersAsync(all));
        Assert.Equal([here], await MembersAsync(admin));
    }

    /// <summary>R-3779: a browser's session answers until its own end and no longer, whatever the token says.</summary>
    [Trait("Requirement", "FR-KRN-IAM-04")]
    [Fact]
    public async Task X2_R3342_a_session_past_its_own_end_answers_no_further_request()
    {
        var person = await _h.UserAsync(Ct, null, "business_user");
        async Task<HttpStatusCode> StatusAsync(Guid session)
        {
            using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), fx.SessionToken(_h.Code, person, session));
            using var answer = await client.GetAsync(new Uri("/api/kernel/me", UriKind.Relative), Ct);
            return answer.StatusCode;
        }

        var (brief, _) = await SignedInAsync(person, minutes: 1);
        var (longer, _) = await SignedInAsync(person, minutes: 30);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (await StatusAsync(brief), await StatusAsync(longer)));
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.OK), (await StatusAsync(brief), await StatusAsync(longer)));
    }

    /// <summary>R-3779: an older entry about a message that carries the mark is left out too; an unmarked one, or one whose message is gone, is listed as always.</summary>
    [Fact]
    public async Task X2_R3779_the_mark_of_the_message_counts_for_its_entries_in_the_change_log()
    {
        var (reader, member) = (await _h.UserAsync(Ct, null, "tenant_admin"), await _h.UserAsync(Ct));
        async Task<bool> ListedAsync(Guid message)
        {
            var changes = System.Text.Json.JsonSerializer.Serialize(new object[] { new { field = "event_code", before = (string?)null, after = "workflow.task_assigned" }, new { field = "user_id", before = (string?)null, after = member.ToString() } });
            await using (var c = await _h.OwnerAsync(null, Ct))
            {
                await AccessHarness.ExecAsync(c, """
                    select aud.append_changes(jsonb_build_array(jsonb_build_object('id', $1::uuid, 'occurred_at', $2::timestamptz, 'actor_user_id', $3::uuid, 'actor_kind', 'system', 'entity_type', 'ntf.outbound_messages',
                        'entity_id', $4::uuid, 'action', 'update', 'source', 'job', 'created_by', $3::uuid, 'changes', $5::jsonb)))
                    """, Ct, Guid.CreateVersion7(), _h.Clock.UtcNow, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId, message, changes);
            }

            var answer = await _h.GetAsync(reader, $"/api/aud/changes?entityType=ntf.outbound_messages&entityId={message}", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return answer.Body.Contains(message.ToString(), StringComparison.Ordinal);
        }

        Assert.False(await ListedAsync(await MessageAsync(member, "a@mail.test", "workflow.task_assigned", marked: true)));
        Assert.True(await ListedAsync(await MessageAsync(member, "b@mail.test", "workflow.task_assigned", marked: false)));
        Assert.True(await ListedAsync(Guid.CreateVersion7()));
    }
}
