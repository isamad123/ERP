using System.Net;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;

namespace Erp.IntegrationTests.PlatformConsole;

/// <summary>
/// Held requests of the platform console (slice S1.17b; FR-ADM-PLT-03, -10, -11; ruling Q7; S1.17a review finding 4): adding or resetting a platform admin
/// or licensing person waits for a second admin; nobody approves their own request nor one of a person whose account they created or reset; requests end
/// after seven days; every step is in the platform audit.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PlatformRequestTests(TenancyFixture fx) : IAsyncLifetime
{
    private PlatformHarness h = null!;

    public async ValueTask InitializeAsync() => h = await PlatformHarness.StartAsync(fx, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await h.DisposeAsync();

    private static string NewEmail() => "held-" + Guid.NewGuid().ToString("N")[..8] + "@vendor.test";

    [Fact]
    public async Task FR_ADM_PLT_10_S117b_adding_a_platform_admin_waits_for_a_second_admin_and_nobody_approves_their_own_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var asker = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var second = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var email = NewEmail();
        var asked = await h.PostConsoleAsync("/api/platform/users", new { email, displayName = "Held Admin", role = PlatformRoles.PlatformAdmin }, asker.AccessToken, ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("requestId").GetGuid();

        // Nothing exists yet and no mail left: the person is created only when the second admin approves.
        await using (var cp = await h.OpenControlPlaneAsync(ct))
        {
            Assert.Equal(0, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_users where email = $1", ct, email));
        }

        Assert.Empty(h.Mail.To(email));

        var own = await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { note = "me" }, asker.AccessToken, ct);
        Assert.Equal(HttpStatusCode.Forbidden, own.Status);
        Assert.Equal("errors.platform.request_own", own.Json.GetProperty("title").GetString());
        Assert.Contains(await h.AuditOfAsync(asker.Id, ct), a => a is ("platform.request.approve", "refused", _, _));

        var approved = await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { note = "known colleague" }, second.AccessToken, ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("applied", approved.Json.GetProperty("status").GetString());
        Assert.Equal(second.Email, approved.Json.GetProperty("decidedByEmail").GetString());
        Assert.NotNull(h.TokenMailedTo(email));
        await using (var cp = await h.OpenControlPlaneAsync(ct))
        {
            // The person was added by the asker (the maker), approved by the second admin, and holds the role.
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_users where email = $1 and role = 'platform_admin' and created_by = $2", ct, email, asker.Id));
        }

        // A request cannot be decided twice.
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { note = "again" }, second.AccessToken, ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_S117b_a_person_the_asker_created_cannot_approve_the_askers_requests()
    {
        var ct = TestContext.Current.CancellationToken;
        var asker = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var trusted = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);

        // The asker adds a second admin (approved by a trusted admin); that second identity must not approve for the asker.
        var email = NewEmail();
        var first = (await h.PostConsoleAsync("/api/platform/users", new { email, displayName = "Second Identity", role = PlatformRoles.PlatformAdmin }, asker.AccessToken, ct)).Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/requests/{first}/approve", new { }, trusted.AccessToken, ct)).Status);
        var person = await h.ActivateAsync(await h.UserIdAsync(email, ct), email, h.TokenMailedTo(email)!, ct);
        var another = await h.PostConsoleAsync("/api/platform/users", new { email = NewEmail(), displayName = "Third", role = PlatformRoles.Licensing }, asker.AccessToken, ct);
        var second = another.Json.GetProperty("requestId").GetGuid();
        var refused = await h.PostConsoleAsync($"/api/platform/requests/{second}/approve", new { }, person.AccessToken, ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal("errors.platform.request_asker_made_approver", refused.Json.GetProperty("title").GetString());

        // A person the asker never touched may.
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/requests/{second}/approve", new { }, trusted.AccessToken, ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_S117b_resetting_or_re_roling_a_licensing_person_is_held_and_other_roles_are_immediate()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var other = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var licensing = await h.PersonAsync(PlatformRoles.Licensing, ct);
        var support = await h.PersonAsync(PlatformRoles.Support, ct);

        // A reset of a licensing person waits; the person can still sign in until the second admin approves.
        var held = await h.PostConsoleAsync($"/api/platform/users/{licensing.Id}/reset-sign-in", new { reason = "lost phone" }, admin.AccessToken, ct);
        Assert.Equal(HttpStatusCode.Accepted, held.Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetConsoleAsync("/api/platform/me", licensing.AccessToken, ct)).Status);
        var id = held.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { }, licensing.AccessToken, ct)).Status); // not even the person it concerns
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { }, other.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/me", licensing.AccessToken, ct)).Status);
        Assert.NotNull(h.TokenMailedTo(licensing.Email));

        // A change of role to licensing is held; a reset of a support person is made at once.
        var roleHeld = await h.PostConsoleAsync($"/api/platform/users/{support.Id}/role", new { role = PlatformRoles.Licensing, reason = "needs licensing" }, admin.AccessToken, ct);
        Assert.Equal(HttpStatusCode.Accepted, roleHeld.Status);
        Assert.Equal(PlatformRoles.Support, (await h.GetConsoleAsync("/api/platform/me", support.AccessToken, ct)).Text("role"));
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/requests/{roleHeld.Json.GetProperty("requestId").GetGuid()}/approve", new { }, other.AccessToken, ct)).Status);
        Assert.Equal(PlatformRoles.Licensing, (await h.GetConsoleAsync("/api/platform/me", support.AccessToken, ct)).Text("role"));
        var plain = await h.PersonAsync(PlatformRoles.ReadOnly, ct);
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync($"/api/platform/users/{plain.Id}/reset-sign-in", new { reason = "lost phone" }, admin.AccessToken, ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_S117b_only_platform_admins_decide_and_a_request_ends_after_seven_days_or_when_withdrawn()
    {
        var ct = TestContext.Current.CancellationToken;
        var asker = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var approver = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var support = await h.PersonAsync(PlatformRoles.Support, ct);
        var provisioning = await h.PersonAsync(PlatformRoles.Provisioning, ct);
        var id = (await h.PostConsoleAsync("/api/platform/users", new { email = NewEmail(), displayName = "Late", role = PlatformRoles.PlatformAdmin }, asker.AccessToken, ct)).Json.GetProperty("requestId").GetGuid();

        // People without the approval permission, and a role that may approve other kinds only, are refused (and the refusal is audited).
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { }, support.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { }, provisioning.AccessToken, ct)).Status);
        Assert.Contains(await h.AuditOfAsync(support.Id, ct), a => a is ("platform.request.approve", "refused", _, _));
        var licensing = await h.PersonAsync(PlatformRoles.Licensing, ct);
        var wrongKind = await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { }, licensing.AccessToken, ct);
        Assert.Equal("errors.platform.request_may_not_approve", wrongKind.Json.GetProperty("title").GetString()); // licensing approves entitlement changes only

        // Only the asker withdraws.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostConsoleAsync($"/api/platform/requests/{id}/withdraw", new { }, approver.AccessToken, ct)).Status);
        var second = (await h.PostConsoleAsync("/api/platform/users", new { email = NewEmail(), displayName = "Withdrawn", role = PlatformRoles.Licensing }, asker.AccessToken, ct)).Json.GetProperty("requestId").GetGuid();
        Assert.Equal("withdrawn", (await h.PostConsoleAsync($"/api/platform/requests/{second}/withdraw", new { }, asker.AccessToken, ct)).Text("status"));
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostConsoleAsync($"/api/platform/requests/{second}/approve", new { }, approver.AccessToken, ct)).Status);

        // After seven days nobody can approve; the list shows it as expired.
        h.Clock.Advance(PlatformRequestRules.Lifetime + TimeSpan.FromMinutes(1));
        await h.SignInAsync(approver, ct);
        var late = await h.PostConsoleAsync($"/api/platform/requests/{id}/approve", new { }, approver.AccessToken, ct);
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
        Assert.Equal("errors.platform.request_expired", late.Json.GetProperty("title").GetString());
        Assert.Equal("expired", (await h.GetConsoleAsync($"/api/platform/requests/{id}", approver.AccessToken, ct)).Text("status"));
    }

    [Fact]
    public async Task FR_ADM_PLT_10_S117b_the_database_refuses_a_request_decided_by_its_asker()
    {
        var ct = TestContext.Current.CancellationToken;
        var asker = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var id = (await h.PostConsoleAsync("/api/platform/users", new { email = NewEmail(), displayName = "Backstop", role = PlatformRoles.PlatformAdmin }, asker.AccessToken, ct)).Json.GetProperty("requestId").GetGuid();
        await using var cp = await h.OpenControlPlaneAsync(ct);
        var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => TenancyFixture.ExecAsync(cp, "update cp.platform_requests set decided_by = requested_by where id = $1", ct, id));
        Assert.Equal(Npgsql.PostgresErrorCodes.CheckViolation, ex.SqlState);
    }
}
