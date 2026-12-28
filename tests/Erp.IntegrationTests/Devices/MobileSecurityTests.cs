using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Api.Identity;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Erp.IntegrationTests.Devices;

/// <summary>
/// The server half of the Release 1.1 mobile security review (slice S1.76b, finding 6) through the real pipeline and a real
/// database: a phone's tokens of one customer do nothing on another customer's host, an altered device claim and a copied refresh token are refused, every limit of the phone
/// rates answers with a retry hint, one address cannot go on guessing sign-ins (R-574), every sign-in, failure, registration, refusal, revoke and wipe is a security event tied to
/// its request by the correlation id the phone was answered, and no token, password, installation identifier or idempotency key reaches a log line at any level.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class MobileSecurityTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim ProvisionGate = new(1, 1);
    private static string? provisionedFor;

    /// <summary>The limit of this host: the shipped one (asserted below) would only make the test slower.</summary>
    private const int Failures = 6;

    private const int Links = 3;

    private readonly Capture _logs = new();
    private SignInThrottleOptions _shipped = null!;
    private IdentityHarness h = null!;

    private string C => "msa" + fx.Suffix;

    private string Other => "msb" + fx.Suffix;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ProvisionGate.WaitAsync(Ct);
        try
        {
            if (provisionedFor != fx.Suffix)
            {
                foreach (var code in new[] { C, Other })
                {
                    await fx.ProvisionAsync(code, Ct);
                    await fx.SetClaimAsync(code, "addons", new JsonArray("mobile.apps"), Ct);
                }

                provisionedFor = fx.Suffix;
            }
        }
        finally
        {
            ProvisionGate.Release();
        }

        var clock = new TestClock();
        var app = await fx.StartAppAsync(null, Ct, services =>
        {
            services.RemoveAll<Erp.BuildingBlocks.Domain.Time.IClock>();
            services.AddSingleton<Erp.BuildingBlocks.Domain.Time.IClock>(clock);
            services.AddSingleton<IStartupFilter, TestRemoteAddressFilter>();
            services.AddSingleton<ILoggerProvider>(_logs);
            _shipped = (SignInThrottleOptions)services.Single(d => d.ServiceType == typeof(SignInThrottleOptions)).ImplementationInstance!;
            services.RemoveAll<SignInThrottleOptions>();
            services.AddSingleton(new SignInThrottleOptions { FailuresPerAddressPerMinute = Failures, PasswordLinksPerAddressPerMinute = Links });
            services.Configure<LoggerFilterOptions>(o =>
            {
                o.Rules.Clear();
                o.MinLevel = LogLevel.Trace; // every line of every level, the framework's too
            });
        });
        h = new IdentityHarness(fx, app, clock);
    }

    public ValueTask DisposeAsync() => h.App.DisposeAsync();

    private sealed record Phone(Guid User, string Login, string Install, string Access, string Refresh)
    {
        public Guid Device { get; } = Guid.Parse((string)new JsonWebTokenHandler().ReadJsonWebToken(Access).GetClaim("did").Value);
    }

    private sealed record Reply(HttpStatusCode Status, string Body, string? Correlation, string? RetryAfter)
    {
        public string? Text(string name) => Body.Length > 0 && JsonDocument.Parse(Body).RootElement is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static object Device(string install) => new { installId = install, platform = "android", appVersion = "1.4.0", osVersion = "14", model = "Pixel Test" };

    private async Task<Reply> SendAsync(string code, HttpMethod method, string path, object? body = null, string? token = null, string? address = null, string? key = null)
    {
        using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(code), token);
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        if (address is not null)
        {
            request.Headers.Add("X-Test-Remote-Address", address);
        }

        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        using var response = await client.SendAsync(request, Ct);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(Ct),
            response.Headers.TryGetValues(Erp.Kernel.Api.Audit.AuditCorrelation.Header, out var c) ? c.Single() : null, response.Headers.RetryAfter?.ToString());
    }

    private Task<Reply> SignInAsync(string code, string login, string install, string password = IdentityHarness.Password, string? address = null) =>
        SendAsync(code, HttpMethod.Post, "/api/iam/auth/sign-in", new { login, password, device = Device(install) }, address: address);

    private async Task<Phone> PhoneAsync(string code)
    {
        var (user, login, _) = await h.ActiveUserAsync(code, Ct);
        var install = "inst-" + Guid.NewGuid().ToString("N");
        var signIn = await SignInAsync(code, login, install);
        Assert.True(signIn.Status == HttpStatusCode.OK, signIn.Body);
        return new Phone(user, login, install, signIn.Text("accessToken")!, signIn.Text("refreshToken")!);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    [Trait("Requirement", "FR-HRM-API-05")]
    [Trait("Requirement", "FR-KRN-TEN-03")]
    public async Task FR_HRM_MSEC_08_S176b_a_phones_tokens_do_nothing_on_another_customers_host_and_an_altered_device_claim_is_refused()
    {
        var phone = await PhoneAsync(C);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(C, HttpMethod.Get, "/api/kernel/mobile/policy", token: phone.Access)).Status);

        // The access token, the refresh token (named with the right installation) and the wipe proof of customer A on customer B's host.
        foreach (var path in new[] { "/api/kernel/mobile/policy", "/api/iam/me/devices", "/api/sync/entities", "/api/kernel/me" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Other, HttpMethod.Get, path, token: phone.Access)).Status);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Other, HttpMethod.Post, "/api/iam/auth/refresh", new { refreshToken = phone.Refresh, device = Device(phone.Install) })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Other, HttpMethod.Post, "/api/iam/auth/device-wipe", new { refreshToken = phone.Refresh })).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(C, HttpMethod.Get, "/api/kernel/mobile/policy", token: phone.Access)).Status); // nothing of it touched the phone at home

        // The device claim is part of the signed token: taken out (to pass as a browser) or changed to another phone, the token is worth nothing.
        var parts = phone.Access.Split('.');
        var claims = JsonNode.Parse(Encoding.UTF8.GetString(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(parts[1])))!.AsObject();
        claims.Remove("did");
        var asBrowser = Rebuilt(parts, claims);
        claims["did"] = Guid.NewGuid().ToString();
        foreach (var forged in new[] { asBrowser, Rebuilt(parts, claims) })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(C, HttpMethod.Get, "/api/kernel/mobile/policy", token: forged)).Status);
        }

        // Signed by this customer's key but naming another person's phone (a server defect would be needed to make one): refused by the registry check.
        var second = await PhoneAsync(C);
        var session = Guid.Parse((string)new JsonWebTokenHandler().ReadJsonWebToken(phone.Access).GetClaim("sid").Value);
        var mixed = await SendAsync(C, HttpMethod.Get, "/api/kernel/mobile/policy", token: fx.SessionToken(C, phone.User, session, second.Device));
        Assert.Equal("errors.iam.session.ended", mixed.Text("title"));
    }

    private static string Rebuilt(string[] parts, JsonObject claims) => parts[0] + "." + Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(claims.ToJsonString()) + "." + parts[2];

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    [Trait("Requirement", "FR-HRM-API-07")]
    public async Task FR_HRM_API_07_S176b_the_person_and_customer_limits_answer_429_with_their_name_and_the_seconds_to_wait()
    {
        var one = await PhoneAsync(C);
        var install = "inst-" + Guid.NewGuid().ToString("N");
        var again = await SignInAsync(C, one.Login, install); // the same person's second phone
        var two = again.Text("accessToken")!;
        foreach (var (setting, limit, calls) in new[] { ("itg.mobile.rate_per_minute.user", "user", 10), ("itg.mobile.tenant_rate_per_minute", "tenant", 100) }) // the lowest values the settings take
        {
            var restore = await h.SetSettingAsync(C, setting, calls.ToString(System.Globalization.CultureInfo.InvariantCulture), null, Ct);
            try
            {
                h.Clock.Advance(TimeSpan.FromSeconds(60 - h.Clock.UtcNow.Second)); // the start of a minute window
                for (var i = 0; i < calls; i++)
                {
                    Assert.Equal(HttpStatusCode.OK, (await SendAsync(C, HttpMethod.Get, "/api/kernel/mobile/policy", token: i % 2 == 0 ? one.Access : two)).Status);
                }

                var limited = await SendAsync(C, HttpMethod.Get, "/api/kernel/mobile/policy", token: two);
                Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
                Assert.Equal("errors.api.rate_limited", limited.Text("title"));
                Assert.Equal(limit, limited.Text("limit"));
                Assert.Equal("60", limited.RetryAfter);
            }
            finally
            {
                await restore();
            }
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    [Trait("Requirement", "NFR-05")]
    public async Task FR_HRM_MSEC_08_R_574_S176b_one_address_is_stopped_after_its_failed_sign_ins_and_nobody_elses_sign_in_is()
    {
        const string Attacker = "203.0.113.7";
        var phone = await PhoneAsync(C);
        h.Clock.Advance(TimeSpan.FromSeconds(60 - h.Clock.UtcNow.Second));

        Assert.Equal(60, _shipped.FailuresPerAddressPerMinute); // on without any setting

        // Failures in one minute from one address, each against another name, so no account's lockout would ever see them.
        for (var i = 0; i < Failures; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(C, "nobody" + i, phone.Install, "Wrong-Pass-1", Attacker)).Status);
        }

        // Then a wait, also for the right password (from a phone never used before): the answer says nothing about an account.
        foreach (var login in new[] { phone.Login, "nobody" })
        {
            var stopped = await SignInAsync(C, login, "inst-" + Guid.NewGuid().ToString("N"), address: Attacker);
            Assert.Equal(HttpStatusCode.TooManyRequests, stopped.Status);
            Assert.Equal("errors.api.rate_limited", stopped.Text("title"));
            Assert.Equal("address", stopped.Text("limit"));
            Assert.Equal("60", stopped.RetryAfter);
        }

        // The other customer's people behind the same address are not stopped (R-2321: each customer has its own count).
        var (_, colleague, _) = await h.ActiveUserAsync(Other, Ct);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(Other, colleague, "inst-" + Guid.NewGuid().ToString("N"), address: Attacker)).Status);

        // An open session goes on from that address (a refresh and its failures never count), and another address signs in.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(C, HttpMethod.Get, "/api/kernel/mobile/policy", token: phone.Access, address: Attacker)).Status);
        for (var i = 0; i < Failures + 2; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(C, HttpMethod.Post, "/api/iam/auth/refresh", new { refreshToken = Guid.NewGuid().ToString("N") + ".wrong", device = Device(phone.Install) }, address: Attacker)).Status);
        }

        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(C, phone.Login, phone.Install, address: "203.0.113.8")).Status);

        // One line for the operator, without the address; every attempt is in the customer's sign-in log with it. The next minute opens again.
        var line = Assert.Single(_logs.Lines, l => l.Contains("Erp.SignInThrottle", StringComparison.Ordinal));
        Assert.DoesNotContain(Attacker, line, StringComparison.Ordinal);
        Assert.Equal((long)Failures, await h.CountAsync(C, "select count(*) from iam.login_attempts where outcome <> 'success' and ip_address = $1", Ct, IPAddress.Parse(Attacker)));
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(C, phone.Login, phone.Install, address: Attacker)).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    [Trait("Requirement", "FR-HRM-API-05")]
    public async Task FR_HRM_MSEC_08_R_574_S176b_M1_guesses_sent_at_the_same_time_are_stopped_at_the_limit_and_an_office_signing_in_together_is_not()
    {
        const string Attacker = "203.0.113.17";
        const string Office = "203.0.113.18";
        var phone = await PhoneAsync(C);
        h.Clock.Advance(TimeSpan.FromSeconds(60 - h.Clock.UtcNow.Second));

        // Many times the limit at once, each against another name: exactly the limit is checked, and nothing else reaches a password check.
        var guesses = await Task.WhenAll(Enumerable.Range(0, Failures * 8).Select(i => SignInAsync(C, "burst" + i, phone.Install, "Wrong-Pass-1", Attacker)));
        Assert.Equal(Failures, guesses.Count(g => g.Status == HttpStatusCode.Unauthorized));
        Assert.Equal(Failures * 7, guesses.Count(g => g.Status == HttpStatusCode.TooManyRequests));
        Assert.Equal((long)Failures, await h.CountAsync(C, "select count(*) from iam.login_attempts where ip_address = $1", Ct, IPAddress.Parse(Attacker)));

        // The people of an office share one address: more right passwords than the limit in the same moment, and everybody is in.
        var (_, first, _) = await h.ActiveUserAsync(C, Ct);
        var (_, second, _) = await h.ActiveUserAsync(C, Ct);
        var office = await Task.WhenAll(Enumerable.Range(0, Failures * 3).Select(i => SendAsync(C, HttpMethod.Post, "/api/iam/auth/sign-in", new { login = i % 2 == 0 ? first : second, password = IdentityHarness.Password }, address: Office)));
        Assert.All(office, o => Assert.True(o.Status == HttpStatusCode.OK, o.Body));

        // The customer sees who it was: one security event with the address (review L2).
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from aud.security_events where event_type = 'iam.sign_in.limit_reached' and details->>'ip_address' = $1 and subject = '/api/iam/auth/sign-in' and severity = 'warning'", Ct, Attacker));
        Assert.Equal(0L, await h.CountAsync(C, "select count(*) from aud.security_events where event_type = 'iam.sign_in.limit_reached' and details->>'ip_address' = $1", Ct, Office));
    }

    /// <summary>R-2321 (product owner, 2026-12-26: "Let known devices through"): what still gets in while an address is stopped, what does not, and that the pass can be used up.</summary>
    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    [Trait("Requirement", "FR-HRM-API-05")]
    public async Task FR_HRM_MSEC_08_S176b_R_2321_while_an_address_is_stopped_a_known_phone_or_browser_signs_in_for_its_own_account_only_and_up_to_a_limit_of_its_own()
    {
        const string Office = "203.0.113.37";
        var phone = await PhoneAsync(C);
        var (_, other, _) = await h.ActiveUserAsync(C, Ct);
        var (_, browserUser, _) = await h.ActiveUserAsync(C, Ct);
        var browser = await BrowserAsync(browserUser, IdentityHarness.Password, null, "203.0.113.38"); // used once before, from elsewhere
        Assert.Equal(HttpStatusCode.OK, browser.Status);
        Assert.NotNull(browser.Mark);
        h.Clock.Advance(TimeSpan.FromSeconds(60 - h.Clock.UtcNow.Second));
        var fresh = "inst-" + Guid.NewGuid().ToString("N");
        await Task.WhenAll(Enumerable.Range(0, Failures).Select(i => SignInAsync(C, "nobody" + i, fresh, "Wrong-Pass-1", Office)));

        // The phone and the browser the person has used before go on, also with a user name in other letters.
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(C, phone.Login.ToUpperInvariant(), phone.Install, address: Office)).Status);
        Assert.Equal(HttpStatusCode.OK, (await BrowserAsync(browserUser, IdentityHarness.Password, browser.Mark, Office)).Status);

        // A new device waits. So does whoever shows a proof that is not one: another account's phone or browser (a colleague guessing with their own), an altered or invented mark, the mark of
        // another customer, and a body that says two names. Existing and unknown accounts get the very same answer.
        var mark = browser.Mark!;
        var altered = mark[..^2] + (mark[^2] == 'A' ? "BA" : "AA");
        var (_, elsewhere, _) = await h.ActiveUserAsync(Other, Ct);
        var foreign = (await BrowserAsync(elsewhere, IdentityHarness.Password, null, "203.0.113.38", Other)).Mark;
        var refused = new List<Reply>
        {
            await SignInAsync(C, phone.Login, fresh, address: Office),
            await SignInAsync(C, other, phone.Install, address: Office),
            await SignInAsync(C, "nobody", phone.Install, address: Office),
            (await BrowserAsync(browserUser, IdentityHarness.Password, null, Office)).Reply,
            (await BrowserAsync(other, IdentityHarness.Password, mark, Office)).Reply,
            (await BrowserAsync("nobody", IdentityHarness.Password, mark, Office)).Reply,
            (await BrowserAsync(browserUser, IdentityHarness.Password, altered, Office)).Reply,
            (await BrowserAsync(browserUser, IdentityHarness.Password, foreign, Office)).Reply,
            await RawAsync($$$"""{"login":"{{{phone.Login}}}","Login":"{{{other}}}","password":"{{{IdentityHarness.Password}}}","device":{"installId":"{{{phone.Install}}}","platform":"android","appVersion":"1.4.0"}}""", Office),
        };
        // A body the server cannot take a name from proves nothing either (review M5): sent in pieces without a stated length, filled up with blanks, no name at all, no JSON, and a request for
        // a password link in a colleague's name.
        var pass = $$"""{"login":"{{other}}","password":"{{IdentityHarness.Password}}"}""";
        refused.AddRange([
            await RawAsync(pass, Office, mark, pieces: true), await RawAsync(pass + new string(' ', 15_000), Office, mark), await RawAsync("{\"password\":\"x\"}", Office, mark),
            await RawAsync("{\"login\":\" \",\"password\":\"x\"}", Office, mark), await RawAsync("[", Office, mark),
        ]);
        Assert.All(refused, r => Assert.Equal(HttpStatusCode.TooManyRequests, r.Status));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await RawAsync(pass, Office, mark, type: "text/plain")).Status); // no step takes it: refused before any step is chosen
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await RawAsync(pass + new string(' ', 17_000), Office, mark)).Status); // larger than any sign-in: not looked at
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await RawAsync(pass + new string(' ', 17_000), Office, mark, pieces: true)).Status);
        Assert.Equal(HttpStatusCode.OK, (await RawAsync($$"""{"login":"{{browserUser}}","password":"{{IdentityHarness.Password}}"}""", Office, mark, pieces: true)).Status); // its own person, in pieces too
        await Task.WhenAll(Enumerable.Range(0, Links).Select(_ => RawAsync("{\"login\":\"nobody\"}", Office, path: "/api/iam/auth/password/forgot")));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await RawAsync($$"""{"login":"{{other}}"}""", Office, mark, path: "/api/iam/auth/password/forgot")).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await RawAsync("{}", Office, mark, path: "/api/iam/auth/password/forgot")).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await RawAsync($$"""{"login":"{{browserUser}}"}""", Office, mark, path: "/api/iam/auth/password/forgot")).Status);
        Assert.Single(refused.Select(r => (r.Text("title"), r.Text("limit"), r.RetryAfter)).Distinct());

        // A revoked phone is not known any more.
        var lost = await PhoneAsync(C);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(C, HttpMethod.Post, $"/api/iam/devices/{lost.Device}/block", new { reason = "lost" }, h.AdminToken(C))).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignInAsync(C, lost.Login, lost.Install, address: Office)).Status);

        // The pass has a limit of its own, for that person only, and the lockout of the account works as ever: the wrong passwords below lock it before the pass is used up.
        for (var i = 0; i < Failures; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(C, phone.Login, phone.Install, "Wrong-Pass-1", Office)).Status);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignInAsync(C, phone.Login, phone.Install, address: Office)).Status);
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from iam.user_credentials where user_id = $1 and locked_until is not null", Ct, phone.User));
        Assert.Equal(HttpStatusCode.OK, (await BrowserAsync(browserUser, IdentityHarness.Password, mark, Office)).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    public async Task FR_HRM_MSEC_08_S176b_R_2321_the_mark_of_a_browser_ends_with_a_new_password_a_disabled_user_and_sign_out_everywhere_and_outlives_an_ordinary_sign_out()
    {
        const string Home = "203.0.113.41";
        const string Office = "203.0.113.42";
        const string NewPassword = "Another-Pass-93";
        h.Clock.Advance(-TimeSpan.FromSeconds(60 + h.Clock.UtcNow.Second)); // the start of the last minute: an access token is checked by the real clock, so it may not begin later
        await Task.WhenAll(Enumerable.Range(0, Failures).Select(i => BrowserAsync("nobody" + i, "Wrong-Pass-1", null, Office)));

        // Everything below happens in the one minute the office's address is stopped. Each person used their browser at home before.
        async Task<(Guid User, string Login, string Access, string Mark)> PersonAsync(string? earlierMark = null)
        {
            var (user, login, _) = await h.ActiveUserAsync(C, Ct);
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            var home = await BrowserAsync(login, IdentityHarness.Password, earlierMark, Home);
            Assert.Equal(HttpStatusCode.OK, home.Status);
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            return (user, login, home.Reply.Text("accessToken")!, home.Mark!);
        }

        async Task<HttpStatusCode> AtOfficeAsync(string login, string mark, string password = IdentityHarness.Password) => (await BrowserAsync(login, password, mark, Office)).Status;

        // An ordinary sign-out keeps the mark: the same person signs in there again tomorrow.
        var a = await PersonAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(C, HttpMethod.Post, "/api/iam/auth/sign-out", token: a.Access)).Status);
        Assert.Equal(HttpStatusCode.OK, await AtOfficeAsync(a.Login, a.Mark));

        // "Sign out everywhere", also when no session was open any more: the mark from before it is worth nothing, a new sign-in earns a new one.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(C, HttpMethod.Post, $"/api/iam/users/{a.User}/revoke-sessions", new { reason = "lost laptop" }, h.AdminToken(C))).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, await AtOfficeAsync(a.Login, a.Mark));
        var b = await PersonAsync();
        await SendAsync(C, HttpMethod.Post, "/api/iam/auth/sign-out", token: b.Access);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(C, HttpMethod.Post, $"/api/iam/users/{b.User}/revoke-sessions", new { reason = "lost laptop" }, h.AdminToken(C))).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, await AtOfficeAsync(b.Login, b.Mark));
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        var again = await BrowserAsync(b.Login, IdentityHarness.Password, b.Mark, Home);
        Assert.Equal(HttpStatusCode.OK, await AtOfficeAsync(b.Login, again.Mark!));

        // A password reset by e-mail and a password changed by the person.
        var c = await PersonAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(C, HttpMethod.Post, "/api/iam/auth/password/forgot", new { login = c.Login }, address: Home)).Status);
        var link = (await h.EmailedAsync(C, c.User, "identity.password_reset", Ct))!["link"];
        var token = Uri.UnescapeDataString(link[Erp.Kernel.Infrastructure.Identity.IdentityEmailService.ResetLinkPath.Length..]);
        Assert.Equal(HttpStatusCode.OK, await AtOfficeAsync(c.Login, c.Mark)); // asking for the link ends nothing
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(C, HttpMethod.Post, "/api/iam/auth/password/reset", new { token, newPassword = NewPassword }, address: Home)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, await AtOfficeAsync(c.Login, c.Mark, NewPassword));

        var d = await PersonAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(C, HttpMethod.Post, "/api/iam/me/password", new { currentPassword = IdentityHarness.Password, newPassword = NewPassword }, d.Access)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, await AtOfficeAsync(d.Login, d.Mark, NewPassword));

        // A disabled user, and the same user enabled again.
        var e = await PersonAsync();
        foreach (var status in new[] { "disabled", "active" })
        {
            Assert.Equal(status == "disabled" ? HttpStatusCode.OK : HttpStatusCode.NoContent, (await SendAsync(C, HttpMethod.Post, $"/api/iam/users/{e.User}/status", new { status, reason = "test" }, h.AdminToken(C))).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, await AtOfficeAsync(e.Login, e.Mark));
        }

        // One session the person ended themself as not theirs: that browser is not known any more.
        var f = await PersonAsync();
        var session = new JsonWebTokenHandler().ReadJsonWebToken(f.Access).GetClaim("sid").Value;
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(C, HttpMethod.Delete, "/api/iam/me/sessions/" + session, token: f.Access)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, await AtOfficeAsync(f.Login, f.Mark));

        // A shared computer: both people are known there, and one of them ending everything takes nothing from the other. A second sign-in of one person does not push the other out.
        var g = await PersonAsync();
        var i = await PersonAsync(g.Mark);
        var shared = (await BrowserAsync(i.Login, IdentityHarness.Password, i.Mark, Home)).Mark!;
        Assert.Equal(i.Mark.Length, shared.Length);
        await SendAsync(C, HttpMethod.Post, $"/api/iam/users/{i.User}/revoke-sessions", new { reason = "test" }, h.AdminToken(C));
        Assert.Equal(HttpStatusCode.OK, await AtOfficeAsync(g.Login, shared));
        Assert.Equal(HttpStatusCode.TooManyRequests, await AtOfficeAsync(i.Login, shared));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await BrowserAsync(i.Login, IdentityHarness.Password, null, Office)).Status); // the office is still stopped: every pass above was the mark's
    }

    private sealed record BrowserReply(Reply Reply, string? Mark)
    {
        public HttpStatusCode Status => Reply.Status;
    }

    /// <summary>A sign-in as the web application sends it, with the mark cookie the browser holds; the mark the answer set, if any.</summary>
    private async Task<BrowserReply> BrowserAsync(string login, string password, string? mark, string address, string? code = null)
    {
        using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(code ?? C));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/iam/auth/sign-in") { Content = new StringContent(JsonSerializer.Serialize(new { login, password }), Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Test-Remote-Address", address);
        request.Headers.Add(BrowserCookies.ClientHeader, BrowserCookies.WebClient);
        if (mark is not null)
        {
            request.Headers.Add("Cookie", $"{BrowserCookies.KnownCookie}={mark}");
        }

        using var response = await client.SendAsync(request, Ct);
        var cookie = response.Headers.TryGetValues("Set-Cookie", out var all) ? all.SingleOrDefault(c => c.StartsWith(BrowserCookies.KnownCookie + "=", StringComparison.Ordinal)) : null;
        if (cookie is not null)
        {
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/api/iam/auth", cookie, StringComparison.OrdinalIgnoreCase);
        }

        return new BrowserReply(new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(Ct), null, response.Headers.RetryAfter?.ToString()), cookie?.Split(';')[0][(BrowserCookies.KnownCookie.Length + 1)..]);
    }

    private async Task<Reply> RawAsync(string body, string address, string? mark = null, bool pieces = false, string type = "application/json", string path = "/api/iam/auth/sign-in")
    {
        using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(C));
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = pieces ? new Pieces(body, type) : new StringContent(body, Encoding.UTF8, type) };
        request.Headers.Add("X-Test-Remote-Address", address);
        if (mark is not null)
        {
            request.Headers.Add(BrowserCookies.ClientHeader, BrowserCookies.WebClient);
            request.Headers.Add("Cookie", $"{BrowserCookies.KnownCookie}={mark}");
        }

        using var response = await client.SendAsync(request, Ct);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(Ct), null, response.Headers.RetryAfter?.ToString());
    }

    /// <summary>A body without a stated length, sent in small pieces.</summary>
    private sealed class Pieces : HttpContent
    {
        private readonly byte[] _body;

        public Pieces(string body, string type)
        {
            _body = Encoding.UTF8.GetBytes(body);
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            foreach (var piece in _body.Chunk(1000))
            {
                await stream.WriteAsync(piece);
                await stream.FlushAsync();
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-08")]
    [Trait("Requirement", "FR-HRM-API-05")]
    public async Task FR_HRM_MSEC_08_S176b_L1_requests_for_a_password_link_are_limited_by_a_number_of_their_own_although_they_always_answer_the_same()
    {
        const string Address = "203.0.113.27";
        var phone = await PhoneAsync(C);
        h.Clock.Advance(TimeSpan.FromSeconds(60 - h.Clock.UtcNow.Second));
        Assert.Equal(20, _shipped.PasswordLinksPerAddressPerMinute); // on without any setting
        Task<Reply> ForgotAsync(string login, string address) => SendAsync(C, HttpMethod.Post, "/api/iam/auth/password/forgot", new { login }, address: address);

        for (var i = 0; i < Links; i++)
        {
            Assert.Equal(HttpStatusCode.Accepted, (await ForgotAsync("nobody" + i, Address)).Status);
        }

        // A known and an unknown name get the same refusal; other addresses and the sign-in of this one go on.
        foreach (var login in new[] { phone.Login, "nobody" })
        {
            var stopped = await ForgotAsync(login, Address);
            Assert.Equal(HttpStatusCode.TooManyRequests, stopped.Status);
            Assert.Equal("60", stopped.RetryAfter);
        }

        Assert.Equal(HttpStatusCode.Accepted, (await ForgotAsync("nobody", "203.0.113.28")).Status);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(C, phone.Login, phone.Install, address: Address)).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-28")]
    [Trait("Requirement", "FR-KRN-TEN-09")]
    public async Task FR_HRM_MOB_28_S199_a_phone_is_removed_and_blocked_while_the_customer_is_read_only_and_never_while_it_is_locked()
    {
        var code = "msw" + fx.Suffix; // its licence is moved: a customer of its own
        await fx.ProvisionAsync(code, Ct);
        await fx.SetClaimAsync(code, "addons", new JsonArray("mobile.apps"), Ct);
        var (own, other, kept) = (await PhoneAsync(code), await PhoneAsync(code), await PhoneAsync(code));
        var admin = h.AdminToken(code);

        await fx.SetDaysAfterEndAsync(code, 20, Ct);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(code, HttpMethod.Post, $"/api/iam/me/devices/{own.Device}/revoke", new { reason = "lost" }, own.Access)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(code, HttpMethod.Post, $"/api/iam/devices/{other.Device}/block", new { reason = "check" }, admin)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(code, HttpMethod.Post, $"/api/iam/devices/{other.Device}/revoke", new { reason = "lost" }, admin)).Status);
        Assert.Equal(2, await h.CountAsync(code, "select count(*) from iam.devices where trust_state = 'revoked' and wipe_requested_at is not null", Ct));

        // Letting a phone in again is a change like any other.
        var trust = await SendAsync(code, HttpMethod.Post, $"/api/iam/devices/{kept.Device}/trust", new { reason = "known" }, admin);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.tenant.read_only"), (trust.Status, trust.Text("title")));

        await fx.SetDaysAfterEndAsync(code, 60, Ct);
        foreach (var (path, token) in new[] { ($"/api/iam/me/devices/{kept.Device}/revoke", kept.Access), ($"/api/iam/devices/{kept.Device}/block", admin), ($"/api/iam/devices/{kept.Device}/revoke", admin) })
        {
            var locked = await SendAsync(code, HttpMethod.Post, path, new { reason = "lost" }, token);
            Assert.Equal((HttpStatusCode.Forbidden, "errors.licence.locked"), (locked.Status, locked.Text("title")));
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-04")]
    [Trait("Requirement", "FR-HRM-MOB-26")]
    [Trait("Requirement", "FR-KRN-TEN-09")]
    public async Task FR_HRM_MSEC_04_MOB_26_S176b_R_1979_a_read_only_customer_takes_the_step_up_of_a_password_unlock_and_nothing_else_and_a_locked_one_refuses_it()
    {
        var code = "msr" + fx.Suffix; // its licence is moved: a customer of its own
        await fx.ProvisionAsync(code, Ct);
        await fx.SetClaimAsync(code, "addons", new JsonArray("mobile.apps"), Ct);
        var phone = await PhoneAsync(code);
        Task<Reply> StepUpAsync(string password) => SendAsync(code, HttpMethod.Post, "/api/iam/step-up", new { currentPassword = password }, phone.Access);

        await fx.SetDaysAfterEndAsync(code, 20, Ct); // read-only: grace is over, the 30 days before the lock have begun
        var stepped = await StepUpAsync(IdentityHarness.Password);
        Assert.True(stepped.Status == HttpStatusCode.OK, stepped.Body);
        Assert.Equal(1, await h.CountAsync(code, "select count(*) from iam.sessions where device_id = $1 and step_up_at is not null", Ct, phone.Device));

        // A wrong password is still refused and still counts towards the account's lockout: the open door is no place to guess.
        Assert.Equal(HttpStatusCode.BadRequest, (await StepUpAsync("Wrong-Pass-1")).Status);
        Assert.Equal(1, await h.CountAsync(code, "select count(*) from iam.user_credentials where user_id = $1 and failed_attempts = 1", Ct, phone.User));

        // The step-up opens no change: another step of the person's own, one beside it in the same class of endpoints, is refused as before.
        var change = await SendAsync(code, HttpMethod.Post, "/api/iam/me/recovery-codes", new { currentPassword = IdentityHarness.Password }, phone.Access);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.tenant.read_only"), (change.Status, change.Text("title")));

        await fx.SetDaysAfterEndAsync(code, 60, Ct); // locked: refused, right password or wrong
        foreach (var password in new[] { IdentityHarness.Password, "Wrong-Pass-1" })
        {
            var locked = await StepUpAsync(password);
            Assert.Equal((HttpStatusCode.Forbidden, "errors.licence.locked"), (locked.Status, locked.Text("title")));
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-14")]
    public async Task FR_HRM_MSEC_14_S176b_a_role_has_its_own_lock_and_session_times_and_the_shortest_of_a_persons_roles_applies_to_nobody_else()
    {
        var (user, login, _) = await h.ActiveUserAsync(C, Ct);
        var other = await PhoneAsync(C);
        await using (var owner = await h.OwnerAsync(C, Ct))
        {
            foreach (var (lockAfter, idle, absolute) in new[] { (3, 600, 4000), (2, 700, 3000) }) // two roles: neither is the stricter one in everything
            {
                var role = Guid.CreateVersion7();
                await IdentityHarness.ExecAsync(owner, "insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Phone rules\"}', 'tenant', now(), $3, now(), $3)",
                    Ct, role, "r" + Guid.NewGuid().ToString("N")[..12], BaselineSeed.SystemUserId);
                await IdentityHarness.ExecAsync(owner, "insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, null, 'test', current_date - 1, now(), $4, now(), $4)",
                    Ct, Guid.CreateVersion7(), user, role, BaselineSeed.SystemUserId);
                foreach (var (key, minutes) in new[] { ("iam.mobile.inactivity_lock_minutes", lockAfter), ("iam.mobile.session_inactive_minutes", idle), ("iam.mobile.session_absolute_minutes", absolute) })
                {
                    await IdentityHarness.ExecAsync(owner, "insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by) values ($1, $2, 'role', $3, to_jsonb($4::int), now(), $5, now(), $5)",
                        Ct, Guid.CreateVersion7(), key, role, minutes, BaselineSeed.SystemUserId);
                }
            }
        }

        async Task<(int Lock, int Idle, int Absolute)> PolicyAsync(string access)
        {
            var policy = JsonDocument.Parse((await SendAsync(C, HttpMethod.Get, "/api/kernel/mobile/policy", token: access)).Body).RootElement;
            return (policy.GetProperty("inactivityLockMinutes").GetInt32(), policy.GetProperty("sessionIdleMinutes").GetInt32(), policy.GetProperty("sessionAbsoluteMinutes").GetInt32());
        }

        var install = "inst-" + Guid.NewGuid().ToString("N");
        var signIn = await SignInAsync(C, login, install);
        Assert.Equal((2, 600, 3000), await PolicyAsync(signIn.Text("accessToken")!));
        Assert.Equal((5, 10080, 43200), await PolicyAsync(other.Access)); // somebody without the roles keeps the customer's values

        // The server applies the times itself, not only the app: the session it made ends after them.
        Assert.Equal(1, await h.CountAsync(C, "select count(*) from iam.sessions where user_id = $1 and device_id is not null and expires_at - created_at <= interval '3000 minutes'", Ct, user));
        Task<Reply> RefreshAsync(string? token, string by) => SendAsync(C, HttpMethod.Post, "/api/iam/auth/refresh", new { refreshToken = token, device = Device(by) });
        var within = await RefreshAsync(signIn.Text("refreshToken"), install);
        Assert.Equal(HttpStatusCode.OK, within.Status);
        h.Clock.Advance(TimeSpan.FromMinutes(601)); // left alone for longer than the role allows: the server ends the session, whatever the app says
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(within.Text("refreshToken"), install)).Status);
        Assert.Equal(1, await h.CountAsync(C, "select count(*) from iam.sessions where user_id = $1 and revoked_reason = 'idle_timeout'", Ct, user));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(other.Refresh, other.Install)).Status); // the one without the role goes on
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-13")]
    [Trait("Requirement", "FR-HRM-API-10")]
    [Trait("Requirement", "FR-HRM-MSEC-04")]
    public async Task FR_HRM_MSEC_13_API_10_S176b_every_step_of_a_phones_life_is_a_security_event_with_the_correlation_id_the_phone_was_answered()
    {
        var (_, login, _) = await h.ActiveUserAsync(C, Ct);
        var install = "inst-" + Guid.NewGuid().ToString("N");

        async Task RecordedAsync(Reply reply, params string[] events)
        {
            Assert.NotNull(reply.Correlation);
            foreach (var type in events)
            {
                Assert.True(await h.CountAsync(C, "select count(*) from aud.security_events where event_type = $1 and details ->> 'correlation_id' = $2", Ct, type, reply.Correlation!) == 1,
                    $"{type} is not recorded once with the request's correlation id");
            }
        }

        var failed = await SignInAsync(C, login, install, "Wrong-Pass-1");
        Assert.Equal(HttpStatusCode.Unauthorized, failed.Status);
        await RecordedAsync(failed, "iam.sign_in_failed");

        var signIn = await SignInAsync(C, login, install);
        await RecordedAsync(signIn, "iam.sign_in_succeeded", "iam.device.registered");
        var access = signIn.Text("accessToken")!;
        var refresh = signIn.Text("refreshToken")!;
        var device = Guid.Parse((string)new JsonWebTokenHandler().ReadJsonWebToken(access).GetClaim("did").Value);

        await RecordedAsync(await SendAsync(C, HttpMethod.Post, "/api/iam/step-up", new { currentPassword = IdentityHarness.Password }, access), "iam.step_up_granted");

        // A copied refresh token on another phone ends the session and leaves its trace.
        var copied = await SendAsync(C, HttpMethod.Post, "/api/iam/auth/refresh", new { refreshToken = refresh, device = Device("inst-" + Guid.NewGuid().ToString("N")) });
        Assert.Equal(HttpStatusCode.Unauthorized, copied.Status);
        await RecordedAsync(copied, "iam.device.binding_mismatch");
        Assert.Equal("errors.iam.session.ended", (await SendAsync(C, HttpMethod.Get, "/api/kernel/mobile/policy", token: access)).Text("title"));

        signIn = await SignInAsync(C, login, install);
        refresh = signIn.Text("refreshToken")!;
        await RecordedAsync(await SendAsync(C, HttpMethod.Post, $"/api/iam/devices/{device}/block", new { reason = "check" }, h.AdminToken(C)), "iam.device.blocked");
        await RecordedAsync(await SignInAsync(C, login, install), "iam.device.sign_in_refused");
        await RecordedAsync(await SendAsync(C, HttpMethod.Post, $"/api/iam/devices/{device}/trust", new { reason = "checked" }, h.AdminToken(C)), "iam.device.trusted");
        signIn = await SignInAsync(C, login, install);
        refresh = signIn.Text("refreshToken")!;
        await RecordedAsync(await SendAsync(C, HttpMethod.Post, $"/api/iam/devices/{device}/revoke", new { reason = "lost" }, h.AdminToken(C)), "iam.device.revoked");
        var wiped = await SendAsync(C, HttpMethod.Post, "/api/iam/auth/device-wipe", new { refreshToken = refresh });
        Assert.Equal(HttpStatusCode.NoContent, wiped.Status);
        await RecordedAsync(wiped, "iam.device.wipe_confirmed");
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-API-13")]
    [Trait("Requirement", "FR-HRM-MSEC-02")]
    public async Task FR_HRM_API_13_MSEC_02_S176b_no_token_password_installation_or_key_of_a_phone_reaches_a_log_line_at_any_level()
    {
        var phone = await PhoneAsync(C);
        const string Wrong = "Wrong-Pass-S176b";
        var key = "k-" + Guid.NewGuid().ToString("N");
        await SignInAsync(C, phone.Login, phone.Install, Wrong);
        await SendAsync(C, HttpMethod.Post, "/api/iam/step-up", new { currentPassword = Wrong }, phone.Access);
        var refreshed = await SendAsync(C, HttpMethod.Post, "/api/iam/auth/refresh", new { refreshToken = phone.Refresh, device = Device(phone.Install) });
        var access = refreshed.Text("accessToken")!;
        var refresh = refreshed.Text("refreshToken")!;
        await SendAsync(C, HttpMethod.Get, "/api/kernel/me", token: access);
        await SendAsync(C, HttpMethod.Get, "/api/sync/receipts?key=" + key, token: access);
        await SendAsync(C, HttpMethod.Post, "/api/kernel/me", new { }, access, key: key); // a key where none belongs
        await SendAsync(C, HttpMethod.Post, "/api/hrm/attendance/mobile-punches", new { direction = "in" }, access, key: key); // a command that is refused
        await SendAsync(C, HttpMethod.Put, "/api/ntf/push-tokens", new { provider = "fcm", token = "push-" + key }, access);
        await SendAsync(Other, HttpMethod.Get, "/api/kernel/me", token: access);
        await SendAsync(C, HttpMethod.Post, $"/api/iam/devices/{phone.Device}/revoke", new { reason = "lost" }, h.AdminToken(C));
        await SendAsync(C, HttpMethod.Get, "/api/kernel/me", token: access);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(C, HttpMethod.Post, "/api/iam/auth/device-wipe", new { refreshToken = refresh })).Status);

        Assert.True(_logs.Lines.Count > 100, "the capture saw no log at all"); // the proof is worth something only when lines were captured
        foreach (var (name, secret) in new[]
        {
            ("password", IdentityHarness.Password), ("wrong password", Wrong), ("installation", phone.Install), ("installation hash", OpaqueTokens.Hash(phone.Install)), ("push token", "push-" + key),
            ("first access token", phone.Access), ("first refresh token", phone.Refresh), ("access token", access), ("refresh token", refresh),
        })
        {
            Assert.DoesNotContain(_logs.Lines, l => l.Contains(secret, StringComparison.Ordinal) ? throw new Xunit.Sdk.XunitException($"the {name} is in a log line of {l[..Math.Min(80, l.Length)]}") : false);
        }

        // The key is in a query string once (the receipts question), which the framework writes at Information; the host's own configuration keeps those lines out.
        Assert.DoesNotContain(_logs.Lines.Where(l => !l.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal)), l => l.Contains(key, StringComparison.Ordinal));
    }

    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Line(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Line(Capture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Lines.Enqueue($"{category}: {formatter(state, exception)} {exception}");
        }
    }
}
