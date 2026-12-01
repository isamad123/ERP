using System.Net;
using System.Security.Claims;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Erp.IntegrationTests.PlatformConsole;

/// <summary>
/// Slice S1.17a, Build items 1, 2 and 4 (FR-ADM-PLT-10; rulings Q1, Q2, Q4): platform sign-in on the console host only,
/// password and authenticator always, lockout, idle and absolute session ends, a disabled person signed out at once, the
/// console's own tokens, and every sign-in and failure in the platform audit with address and correlation id.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PlatformSignInTests(TenancyFixture fx) : IAsyncLifetime
{
    private PlatformHarness h = null!;

    public async ValueTask InitializeAsync() => h = await PlatformHarness.StartAsync(fx, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await h.App.DisposeAsync();

    [Fact]
    public async Task FR_ADM_PLT_10_an_admin_activates_from_the_link_enrols_an_authenticator_and_signs_in_on_the_console_host_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var (id, email, token) = await h.InviteAsync(PlatformRoles.PlatformAdmin, ct);

        // The activation link works once: the authenticator to set up, then password and first code together.
        var admin = await h.ActivateAsync(id, email, token, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/activation", new { token }, ct: ct)).Status);

        var me = await h.GetConsoleAsync("/api/platform/me", admin.AccessToken, ct);
        Assert.Equal(HttpStatusCode.OK, me.Status);
        Assert.Equal(email, me.Text("email"));
        Assert.Equal(PlatformRoles.PlatformAdmin, me.Text("role"));

        // A later sign-in: password, then a current authenticator code (never the password alone).
        var first = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email, password = PlatformHarness.Password }, ct: ct);
        Assert.Equal("mfa_required", first.Text("outcome"));
        Assert.Null(first.Text("accessToken"));
        await h.SignInAsync(admin, ct);

        // The same paths on a customer's host answer exactly like a path that does not exist.
        var customer = TenancyFixture.HostOf(fx.CodeA);
        var onCustomer = await h.GetAsync(customer, "/api/platform/me", admin.AccessToken, ct);
        Assert.Equal(HttpStatusCode.NotFound, onCustomer.Status);
        Assert.Equal(string.Empty, onCustomer.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await h.PostAsync(customer, "/api/platform/auth/sign-in", new { email, password = PlatformHarness.Password }, ct: ct)).Status);
        Assert.Equal((await h.GetAsync(customer, "/api/no/such/path", fx.Token(fx.CodeA), ct)).Status, (await h.GetAsync(customer, "/api/platform/users", fx.Token(fx.CodeA), ct)).Status);

        // Customer endpoints never answer on the console host.
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetConsoleAsync("/api/org/companies", fx.Token(fx.CodeA), ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.PostConsoleAsync("/api/iam/auth/sign-in", new { login = "x", password = "y" }, ct: ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_a_customer_token_is_refused_by_every_platform_endpoint_and_a_platform_token_by_customer_endpoints()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);

        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/me", fx.Token(fx.CodeA), ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/users", fx.Token(fx.CodeA), ct)).Status);

        // A customer-key token dressed as a platform one (platform audience, the person's own ids) is refused: wrong key.
        var forged = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = TenancyFixture.Issuer,
            Audience = "erp-platform-console",
            Subject = new ClaimsIdentity([new Claim("sub", admin.Id.ToString()), new Claim("sid", Guid.NewGuid().ToString()), new Claim("platform", "1")]),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256)), SecurityAlgorithms.EcdsaSha256),
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/me", forged, ct)).Status);

        // The platform token on a customer's host: customer endpoints refuse it (its key and audience are the console's).
        var customer = TenancyFixture.HostOf(fx.CodeA);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetAsync(customer, "/api/org/companies", admin.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetAsync(customer, "/api/kernel/me", admin.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetConsoleAsync("/api/platform/me", admin.AccessToken, ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_five_wrong_passwords_lock_the_platform_account_for_fifteen_minutes()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Support, ct);
        for (var i = 0; i < 5; i++)
        {
            var wrong = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = "Wrong-password-1" }, ct: ct);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.Status);
        }

        // Locked: even the right password answers the same failure, unknown e-mails too.
        var locked = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = person.Password }, ct: ct);
        var unknown = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = "nobody@vendor.test", password = person.Password }, ct: ct);
        Assert.Equal(HttpStatusCode.Unauthorized, locked.Status);
        Assert.Equal(unknown.Body, locked.Body);

        h.Clock.Advance(TimeSpan.FromMinutes(15));
        await h.SignInAsync(person, ct);
        var audit = await h.AuditOfAsync(person.Id, ct);
        Assert.Equal(6, audit.Count(a => a is ("platform.sign_in", "failed", _, _))); // five wrong passwords and the try while locked
        Assert.Contains(audit, a => a.Action == "platform.locked");
        Assert.All(audit.Where(a => a.Action.StartsWith("platform.sign_in", StringComparison.Ordinal)), a => Assert.NotNull(a.Correlation));
    }

    [Fact]
    public async Task FR_ADM_PLT_10_wrong_authenticator_codes_count_towards_the_lock_and_a_code_is_used_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Licensing, ct);
        for (var i = 0; i < 5; i++)
        {
            var first = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = person.Password }, ct: ct);
            Assert.Equal("mfa_required", first.Text("outcome"));
            Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/mfa", new { challengeToken = first.Text("challengeToken"), code = "000000" }, ct: ct)).Status);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = person.Password }, ct: ct)).Status);
        h.Clock.Advance(TimeSpan.FromMinutes(16));

        // A code that worked once is refused the second time (replay), even inside its 30 seconds.
        var a = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = person.Password }, ct: ct);
        var code = h.Code(person.Secret);
        Assert.Equal(HttpStatusCode.OK, (await h.PostConsoleAsync("/api/platform/auth/mfa", new { challengeToken = a.Text("challengeToken"), code }, ct: ct)).Status);
        var b = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = person.Password }, ct: ct);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/mfa", new { challengeToken = b.Text("challengeToken"), code }, ct: ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_a_session_idle_fifteen_minutes_ends_and_no_session_outlives_eight_hours()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.ReadOnly, ct);

        // Activity keeps it open (each request moves the idle clock); a refresh is not activity.
        h.Clock.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(HttpStatusCode.OK, (await h.GetConsoleAsync("/api/platform/me", await FreshAsync(person, ct), ct)).Status);
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        var refreshed = await h.PostConsoleAsync("/api/platform/auth/refresh", new { refreshToken = person.RefreshToken }, ct: ct);
        Assert.Equal(HttpStatusCode.OK, refreshed.Status);
        person.AccessToken = refreshed.Text("accessToken")!;
        person.RefreshToken = refreshed.Text("refreshToken")!;
        h.Clock.Advance(TimeSpan.FromMinutes(5)); // 15 minutes since the last real request
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/me", await FreshAsync(person, ct), ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/refresh", new { refreshToken = person.RefreshToken }, ct: ct)).Status);
        Assert.Contains(await h.AuditOfAsync(person.Id, ct), a => a.Action == "platform.session_ended");

        // Absolute end: busy all day, still over at 8 hours.
        await h.SignInAsync(person, ct);
        for (var minutes = 0; minutes < 8 * 60; minutes += 10)
        {
            h.Clock.Advance(TimeSpan.FromMinutes(10));
            if (minutes + 10 < 8 * 60 - 1)
            {
                Assert.Equal(HttpStatusCode.OK, (await h.GetConsoleAsync("/api/platform/me", await FreshAsync(person, ct), ct)).Status);
            }
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/me", await FreshAsync(person, ct), ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_a_disabled_platform_user_is_signed_out_at_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var admin = await h.PersonAsync(PlatformRoles.PlatformAdmin, ct);
        var person = await h.PersonAsync(PlatformRoles.Provisioning, ct);
        Assert.Equal(HttpStatusCode.OK, (await h.GetConsoleAsync("/api/platform/me", person.AccessToken, ct)).Status);

        var disabled = await h.PostConsoleAsync($"/api/platform/users/{person.Id}/status", new { status = "disabled", reason = "left the company" }, admin.AccessToken, ct);
        Assert.True(disabled.Status == HttpStatusCode.OK, disabled.Body);

        // The access token has minutes left, but every request checks the session again.
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/me", person.AccessToken, ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/refresh", new { refreshToken = person.RefreshToken }, ct: ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = person.Password }, ct: ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_refresh_rotates_and_a_replaced_refresh_token_ends_the_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Support, ct);
        var old = person.RefreshToken;
        var next = await h.PostConsoleAsync("/api/platform/auth/refresh", new { refreshToken = old }, ct: ct);
        Assert.Equal(HttpStatusCode.OK, next.Status);
        Assert.NotEqual(old, next.Text("refreshToken"));

        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/refresh", new { refreshToken = old }, ct: ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostConsoleAsync("/api/platform/auth/refresh", new { refreshToken = next.Text("refreshToken") }, ct: ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetConsoleAsync("/api/platform/me", next.Text("accessToken"), ct)).Status);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_the_browser_keeps_its_refresh_token_in_an_http_only_cookie_of_the_console_path()
    {
        var ct = TestContext.Current.CancellationToken;
        var (id, email, token) = await h.InviteAsync(PlatformRoles.Support, ct);
        var person = await h.ActivateAsync(id, email, token, ct);
        var first = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email, password = person.Password }, ct: ct);
        using var client = h.Console();
        client.DefaultRequestHeaders.Add("X-Erp-Client", "web");
        using var response = await client.PostAsync("/api/platform/auth/mfa", System.Net.Http.Json.JsonContent.Create(new { challengeToken = first.Text("challengeToken"), code = h.Code(person.Secret) }), ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("refreshToken\":\"", body, StringComparison.Ordinal);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("__Secure-erp_prt=", cookie, StringComparison.Ordinal);
        Assert.Contains("path=/api/platform/auth", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FR_ADM_PLT_10_every_sign_in_and_failure_is_audited_with_the_address_and_correlation_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Support, ct);
        h.Clock.Advance(TimeSpan.FromSeconds(1)); // each step at its own moment, so the audit's order is the order of the steps
        await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = "Not-the-password-1" }, ct: ct);
        await h.SignInAsync(person, ct);
        await h.PostConsoleAsync("/api/platform/auth/sign-out", null, person.AccessToken, ct);

        var audit = await h.AuditOfAsync(person.Id, ct);
        Assert.Equal(["platform.activation", "platform.sign_in", "platform.sign_in", "platform.sign_in", "platform.sign_out"], audit.Select(a => a.Action).ToList());
        Assert.Equal(["success", "success", "failed", "success", "success"], audit.Select(a => a.Outcome).ToList());
        Assert.All(audit, a => Assert.NotNull(a.Correlation));
        Assert.Equal(5, audit.Select(a => a.Correlation).Distinct().Count() + 1); // activation and its first sign-in share one request

        // An unknown e-mail is recorded too, with no person and the e-mail typed.
        var typed = "unknown-" + Guid.NewGuid().ToString("N")[..8] + "@vendor.test";
        await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = typed, password = "x" }, ct: ct);
        await using var cp = await h.OpenControlPlaneAsync(ct);
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where platform_user_id is null and details->>'email' = $1 and outcome = 'failed'", ct, typed));
    }

    [Fact]
    public async Task FR_ADM_PLT_10_review1_parallel_guesses_cannot_pass_the_lock()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Licensing, ct);

        // 20 wrong passwords sent together: at most five are checked, the rest meet the lock.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = "Wrong-password-9" }, ct: ct)));
        await using var cp = await h.OpenControlPlaneAsync(ct);
        Assert.Equal(5, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where platform_user_id = $1 and details->>'reason' = 'bad_password'", ct, person.Id));
        Assert.Equal(15, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where platform_user_id = $1 and details->>'reason' = 'locked'", ct, person.Id));

        // 20 wrong codes sent together on one challenge: the same.
        h.Clock.Advance(TimeSpan.FromMinutes(16));
        var first = await h.PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = person.Password }, ct: ct);
        Assert.Equal("mfa_required", first.Text("outcome"));
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => h.PostConsoleAsync("/api/platform/auth/mfa", new { challengeToken = first.Text("challengeToken"), code = "000000" }, ct: ct)));
        Assert.Equal(5, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where platform_user_id = $1 and details->>'reason' = 'bad_code'", ct, person.Id));
        Assert.Equal(2, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where platform_user_id = $1 and action = 'platform.locked'", ct, person.Id));
    }

    [Fact]
    public async Task FR_ADM_PLT_10_review9_used_and_expired_tokens_do_not_pile_up()
    {
        var ct = TestContext.Current.CancellationToken;
        var person = await h.PersonAsync(PlatformRoles.Support, ct);
        for (var day = 0; day < 5; day++)
        {
            await h.SignInAsync(person, ct); // a challenge per sign-in, used at once
            h.Clock.Advance(TimeSpan.FromDays(1));
        }

        await h.SignInAsync(person, ct);
        await using var cp = await h.OpenControlPlaneAsync(ct);
        // The activation link and the old challenges have gone; the last day's challenges stay until the next day.
        Assert.True(await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_tokens where platform_user_id = $1", ct, person.Id) <= 2);
    }

    /// <summary>A new access token from the refresh token (access tokens last 5 minutes; the test clock moves faster).</summary>
    private async Task<string> FreshAsync(PlatformPerson person, CancellationToken ct)
    {
        var answer = await h.PostConsoleAsync("/api/platform/auth/refresh", new { refreshToken = person.RefreshToken }, ct: ct);
        if (answer.Status == HttpStatusCode.OK)
        {
            person.AccessToken = answer.Text("accessToken")!;
            person.RefreshToken = answer.Text("refreshToken")!;
        }

        return person.AccessToken;
    }
}
