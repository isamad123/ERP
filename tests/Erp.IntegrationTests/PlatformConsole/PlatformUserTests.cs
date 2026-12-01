using System.Net;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;

namespace Erp.IntegrationTests.PlatformConsole;

/// <summary>
/// Slice S1.17a, Build items 3 and 4 (FR-ADM-PLT-10, ruling Q3): platform users and roles managed by a platform admin, one
/// role per person, separation of duties, nobody acting on themselves, the last admin kept, and the audit screen's search.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PlatformUserTests(TenancyFixture fx) : IAsyncLifetime
{
    private PlatformHarness h = null!;

    public async ValueTask InitializeAsync() => h = await PlatformHarness.StartAsync(fx, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await h.App.DisposeAsync();

    [Fact]
    public async Task FR_ADM_PLT_10_an_admin_adds_a_person_with_one_role_and_the_link_lets_them_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var email = "new-" + Guid.NewGuid().ToString("N")[..8] + "@vendor.test";
        var created = await h.PostConsoleAsync("/api/platform/users", new { email = email.ToUpperInvariant(), displayName = "New Person", role = PlatformRoles.Licensing }, admin.AccessToken, ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var user = created.Json.GetProperty("user");
        Assert.Equal(email, user.GetProperty("email").GetString());
        Assert.Equal(PlatformRoles.Licensing, user.GetProperty("role").GetString());
        Assert.False(user.GetProperty("activated").GetBoolean());
        var url = created.Json.GetProperty("activationLink").GetProperty("url").GetString()!;
        Assert.StartsWith($"https://{TenancyFixture.ConsoleHost}/activate?token=", url, StringComparison.Ordinal);

        // The same e-mail again is refused; an unknown role is refused.
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync("/api/platform/users", new { email, displayName = "Again", role = PlatformRoles.Support }, admin.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostConsoleAsync("/api/platform/users", new { email = "x" + email, displayName = "X", role = "super_user" }, admin.AccessToken, ct)).Status);

        var token = Uri.UnescapeDataString(url[(url.IndexOf("token=", StringComparison.Ordinal) + 6)..]);
        var person = await h.ActivateAsync(user.GetProperty("id").GetGuid(), email, token, ct);
        var me = await h.GetConsoleAsync("/api/platform/me", person.AccessToken, ct);
        Assert.Equal(PlatformRoles.Licensing, me.Text("role"));
        Assert.Contains(PlatformPermissions.EntitlementsManage, me.Json.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        Assert.DoesNotContain(PlatformPermissions.TenantsProvision, me.Json.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
    }

    [Fact]
    public async Task FR_ADM_PLT_10_roles_separate_duties_and_a_refused_request_is_audited()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var role in new[] { PlatformRoles.Provisioning, PlatformRoles.Licensing, PlatformRoles.Support, PlatformRoles.ReadOnly })
        {
            var person = await h.PersonAsync(role, ct);
            Assert.Equal(HttpStatusCode.Forbidden, (await h.GetConsoleAsync("/api/platform/users", person.AccessToken, ct)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync("/api/platform/users", new { email = "z@vendor.test", displayName = "Z", role }, person.AccessToken, ct)).Status);
            Assert.Contains(await h.AuditOfAsync(person.Id, ct), a => a is ("platform.users.list", "refused", _, _));
            var audit = await h.GetConsoleAsync("/api/platform/audit", person.AccessToken, ct);
            Assert.Equal(role is PlatformRoles.Support or PlatformRoles.ReadOnly ? HttpStatusCode.OK : HttpStatusCode.Forbidden, audit.Status);
        }

        // The matrix itself: provisioning, licensing and support never share their duties.
        Assert.False(PlatformRoles.Allows(PlatformRoles.Provisioning, PlatformPermissions.EntitlementsManage));
        Assert.False(PlatformRoles.Allows(PlatformRoles.Licensing, PlatformPermissions.TenantsLifecycle));
        Assert.False(PlatformRoles.Allows(PlatformRoles.Support, PlatformPermissions.TenantsLifecycle));
        Assert.False(PlatformRoles.Allows(PlatformRoles.PlatformAdmin, PlatformPermissions.TenantsProvision));
        Assert.True(PlatformRoles.Allows(PlatformRoles.Support, PlatformPermissions.Backups));
    }

    [Fact]
    public async Task FR_ADM_PLT_10_nobody_changes_themselves_and_the_last_admin_who_can_sign_in_is_kept()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        foreach (var (path, body) in new (string, object)[]
        {
            ($"/api/platform/users/{admin.Id}/role", new { role = PlatformRoles.Support, reason = "test" }),
            ($"/api/platform/users/{admin.Id}/status", new { status = "disabled", reason = "test" }),
            ($"/api/platform/users/{admin.Id}/reset-sign-in", new { reason = "test" }),
        })
        {
            var refused = await h.PostConsoleAsync(path, body, admin.AccessToken, ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.Status);
            Assert.Equal("errors.platform.not_on_yourself", refused.Text("title"));
        }

        // The last platform admin who can sign in is never demoted or disabled. Through the console the caller is always an
        // admin who can sign in, so the rule is a second barrier: proven here on the service with every other admin unable to sign in.
        var actor = await h.PersonAsync(PlatformRoles.Support, ct); // the service is called directly; the endpoint's role check is not part of this proof
        await using var cp = await h.OpenControlPlaneAsync(ct);
        var hidden = new List<Guid>();
        await using (var command = new Npgsql.NpgsqlCommand("select id from cp.platform_users where role = 'platform_admin' and status = 'active' and mfa_enrolled and id <> $1", cp))
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = admin.Id });
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                hidden.Add(reader.GetGuid(0));
            }
        }

        var users = new Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformUsers(fx.Options, h.Clock);
        var caller = new Erp.Kernel.Application.ControlPlane.PlatformConsole.PlatformCaller(actor.Id, Guid.NewGuid(), actor.Email, "Actor", PlatformRoles.PlatformAdmin);
        var request = new Erp.Kernel.Application.ControlPlane.PlatformConsole.PlatformRequestInfo(null, null, null);
        try
        {
            await TenancyFixture.ExecAsync(cp, "update cp.platform_users set mfa_enrolled = false where id = any($1)", ct, hidden.ToArray());
            Assert.Equal("errors.platform.last_admin", (await users.ChangeStatusAsync(caller, admin.Id, "disabled", "test", request, ct)).Error);
            Assert.Equal("errors.platform.last_admin", (await users.ChangeRoleAsync(caller, admin.Id, PlatformRoles.Support, "test", request, ct)).Error);
        }
        finally
        {
            await TenancyFixture.ExecAsync(cp, "update cp.platform_users set mfa_enrolled = true where id = any($1)", ct, hidden.ToArray());
        }

        var other = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/users/{admin.Id}/role", new { role = PlatformRoles.Support, reason = "moves to support" }, other.AccessToken, ct)).Status);

        // A reason is required for every change.
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostConsoleAsync($"/api/platform/users/{admin.Id}/status", new { status = "disabled" }, other.AccessToken, ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_a_reset_ends_the_old_password_and_authenticator_and_issues_a_new_link()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var person = await h.PersonAsync(PlatformRoles.Support, ct);
        var reset = await h.PostConsoleAsync($"/api/platform/users/{person.Id}/reset-sign-in", new { reason = "lost phone" }, admin.AccessToken, ct);
        Assert.True(reset.Status == HttpStatusCode.OK, reset.Body);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/me", person.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = person.Password }, ct: ct)).Status);

        var url = reset.Json.GetProperty("activationLink").GetProperty("url").GetString()!;
        var again = await h.ActivateAsync(person.Id, person.Email, Uri.UnescapeDataString(url[(url.IndexOf("token=", StringComparison.Ordinal) + 6)..]), ct);
        Assert.Equal(HttpStatusCode.OK, (await h.GetConsoleAsync("/api/platform/me", again.AccessToken, ct)).Status);

        // The old authenticator no longer signs in.
        var first = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = person.Password }, ct: ct);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/mfa", new { challengeToken = first.Text("challengeToken"), code = h.Code(person.Secret) }, ct: ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_the_audit_screen_finds_actions_by_person_action_and_outcome()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var reader = await h.PersonAsync(PlatformRoles.ReadOnly, ct);
        await h.GetConsoleAsync("/api/platform/users", reader.AccessToken, ct); // refused, audited
        await h.PostConsoleAsync($"/api/platform/users/{reader.Id}/role", new { role = PlatformRoles.Support, reason = "audit test" }, admin.AccessToken, ct);

        // The role change applies at the next request (support, like read-only, may read the audit).
        Assert.Equal(HttpStatusCode.OK, (await h.GetConsoleAsync($"/api/platform/audit?userId={admin.Id}", reader.AccessToken, ct)).Status);
        var search = await h.GetConsoleAsync($"/api/platform/audit?userId={admin.Id}&action=platform.users&outcome=success", admin.AccessToken, ct);
        Assert.Equal(HttpStatusCode.OK, search.Status);
        var rows = search.Json.GetProperty("rows").EnumerateArray().ToList();
        var change = Assert.Single(rows, r => r.GetProperty("action").GetString() == "platform.users.role");
        Assert.Equal(admin.Email, change.GetProperty("email").GetString());
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, change.GetProperty("correlationId").ValueKind);
        Assert.Contains("audit test", change.GetProperty("details").GetString(), StringComparison.Ordinal);

        var refusals = await h.GetConsoleAsync($"/api/platform/audit?userId={reader.Id}&outcome=refused", admin.AccessToken, ct);
        Assert.Single(refusals.Json.GetProperty("rows").EnumerateArray(), r => r.GetProperty("action").GetString() == "platform.users.list");
        Assert.Equal(HttpStatusCode.BadRequest, (await h.GetConsoleAsync("/api/platform/audit?outcome=maybe", admin.AccessToken, ct)).Status);
    }
}
