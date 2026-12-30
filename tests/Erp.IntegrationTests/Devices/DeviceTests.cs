using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Erp.IntegrationTests.Devices;

/// <summary>
/// Slice S1.61a acceptance through the real API pipeline and a real customer database (PostgreSQL, no mocks): mobile sign-in registers and binds the phone,
/// device limits, the per-request check of revoked and blocked phones, the wipe flow, the session reuse flow on a phone, trust policy and step-up gates of
/// the HR functions, minimum version, the mobile licence, risk signals, deprovisioning, the wipe reminder job, and that no installation identifier or token
/// appears in any answer, log or audit entry. Time moves with the harness clock.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class DeviceTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly SemaphoreSlim ProvisionGate = new(1, 1);
    private static string? provisionedFor;

    private IdentityHarness h = null!;

    private string C => "mob" + fx.Suffix;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await ProvisionGate.WaitAsync(Ct);
        try
        {
            if (provisionedFor != fx.Suffix)
            {
                await fx.ProvisionAsync(C, Ct);
                await fx.SetClaimAsync(C, "addons", new JsonArray("mobile.apps"), Ct);
                provisionedFor = fx.Suffix;
            }
        }
        finally
        {
            ProvisionGate.Release();
        }

        // The identity harness's host, with a file store (the payslip endpoints behind the gate need one) and the test clock.
        var clock = new TestClock();
        var app = await fx.StartAppAsync(null, Ct, services =>
        {
            services.RemoveAll<Erp.BuildingBlocks.Domain.Time.IClock>();
            services.AddSingleton<Erp.BuildingBlocks.Domain.Time.IClock>(clock);
            Documents.DocumentTestServices.Register(services, _files);
        });
        h = new IdentityHarness(fx, app, clock);
    }

    private readonly string _files = Directory.CreateTempSubdirectory("erp-devices-").FullName;

    public async ValueTask DisposeAsync()
    {
        await h.App.DisposeAsync();
        Directory.Delete(_files, recursive: true);
    }

    private sealed record Asker(Guid UserId) : Erp.BuildingBlocks.Application.Security.ICurrentActor;

    private static object Phone(string installId, string version = "1.4.0", object? signals = null, DateTimeOffset? deviceTime = null) =>
        new { installId, platform = "android", appVersion = version, osVersion = "14", model = "Pixel Test", riskSignals = signals, deviceTime };

    private static string NewInstall()
    {
        var install = "inst-" + Guid.NewGuid().ToString("N");
        Installs[OpaqueTokens.Hash(install)] = install; // never stored by the server: the tests remember what they sent
        return install;
    }

    private Task<Answer> MobileSignInAsync(string username, string installId, string version = "1.4.0", object? signals = null, string password = IdentityHarness.Password) =>
        h.PostAsync(C, "/api/iam/auth/sign-in", new { login = username, password, device = Phone(installId, version, signals, h.Clock.UtcNow.AddSeconds(42)) }, ct: Ct);

    /// <summary>A phone's refresh: the app always names its installation (review S1.61a M2).</summary>
    private Task<Answer> PhoneRefreshAsync(string refreshToken, string installId, string model = "Pixel Test", string version = "1.4.0") =>
        h.PostAsync(C, "/api/iam/auth/refresh", new { refreshToken, device = new { installId, platform = "android", appVersion = version, osVersion = "14", model } }, ct: Ct);

    private async Task<(Guid User, string Username)> PersonAsync()
    {
        var (user, username, _) = await h.ActiveUserAsync(C, Ct);
        return (user, username);
    }

    private static Guid DeviceOf(string accessToken) => Guid.Parse((string)new JsonWebTokenHandler().ReadJsonWebToken(accessToken).GetClaim("did").Value);

    private async Task<T> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var c = await h.OwnerAsync(C, Ct);
        await using var command = new Npgsql.NpgsqlCommand(sql, c);
        foreach (var v in values)
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = v });
        }

        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task ExecAsync(string sql, params object?[] values)
    {
        await using var c = await h.OwnerAsync(C, Ct);
        await IdentityHarness.ExecAsync(c, sql, Ct, values);
    }

    private Task<Func<Task>> SettingAsync(string key, string json) => h.SetSettingAsync(C, key, json, null, Ct);

    [Fact]
    public async Task FR_HRM_MOB_24_FR_KRN_SYN_01_IAM_19_mobile_sign_in_registers_the_phone_binds_the_session_and_keeps_no_installation_identifier()
    {
        var (user, name) = await PersonAsync();
        var install = NewInstall();
        var signIn = await MobileSignInAsync(name, install);
        Assert.True(signIn.Status == HttpStatusCode.OK, signIn.Body);
        var access = signIn.Text("accessToken")!;
        var refresh = signIn.Text("refreshToken")!;
        var device = DeviceOf(access);

        // Registered once, owned by the person, the session bound to it; the installation identifier is kept only as its hash.
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from iam.devices where user_id = $1", Ct, user));
        Assert.Equal(OpaqueTokens.Hash(install), await ScalarAsync<string>("select install_id_hash from iam.devices where id = $1", device));
        Assert.Equal("trusted", await ScalarAsync<string>("select trust_state from iam.devices where id = $1", device)); // shipped default: trusted after a full sign-in
        Assert.Equal(42, await ScalarAsync<int>("select clock_skew_seconds from iam.devices where id = $1", device)); // SYN-10
        Assert.Equal(device, await ScalarAsync<Guid>("select device_id from iam.sessions where id = $1", Guid.Parse(signIn.Text("sessionId")!)));

        // The mobile session lives by the mobile settings (30 days by default), not the browser's.
        var expires = await ScalarAsync<DateTime>("select expires_at from iam.sessions where id = $1", Guid.Parse(signIn.Text("sessionId")!));
        Assert.InRange((new DateTimeOffset(expires, TimeSpan.Zero) - h.Clock.UtcNow).TotalDays, 29.9, 30.1);

        // Signing in again on the same phone is not a new registration and replaces its earlier session.
        var again = await MobileSignInAsync(name, install);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal(device, DeviceOf(again.Text("accessToken")!));
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from iam.devices where user_id = $1", Ct, user));
        Assert.Equal("device_new_session", await ScalarAsync<string>("select revoked_reason from iam.sessions where id = $1", Guid.Parse(signIn.Text("sessionId")!)));

        // The person sees the phone in their own list; refresh keeps the binding.
        var mine = await h.GetAsync(C, "/api/iam/me/devices", again.Text("accessToken"), Ct);
        Assert.Equal(HttpStatusCode.OK, mine.Status);
        Assert.Equal(device, mine.Json[0].GetProperty("id").GetGuid());
        Assert.True(mine.Json[0].GetProperty("isCurrent").GetBoolean());
        var refreshed = await PhoneRefreshAsync(again.Text("refreshToken")!, install);
        Assert.Equal(HttpStatusCode.OK, refreshed.Status);
        Assert.Equal(device, DeviceOf(refreshed.Text("accessToken")!));

        // MOB-29: the owner is told about the new phone (the notification event names the owner as recipient, never the installation).
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from iam.outbox_messages where event_type = 'iam.device.registered' and aggregate_id = $1 and payload ->> 'user' = $2", Ct, device, user.ToString()));

        // MSEC-13 / no secret anywhere: registration is a security event; the installation identifier and the tokens are in no answer, event, audit or log row.
        Assert.True(await h.CountAsync(C, "select count(*) from aud.security_events where event_type = 'iam.device.registered' and subject = $1", Ct, "iam.device:" + device) == 1);
        foreach (var secret in new[] { install, refresh, access })
        {
            Assert.DoesNotContain(secret, mine.Body, StringComparison.Ordinal);
            Assert.Equal(0L, await h.CountAsync(C, """
                select (select count(*) from aud.security_events where details::text like '%' || $1 || '%')
                     + (select count(*) from aud.change_log where changes::text like '%' || $1 || '%')
                     + (select count(*) from iam.outbox_messages where payload::text like '%' || $1 || '%')
                     + (select count(*) from iam.login_attempts where username like '%' || $1 || '%')
                     + (select count(*) from iam.devices where row_to_json(devices)::text like '%' || $1 || '%')
                """, Ct, secret));
        }
    }

    [Fact]
    public async Task FR_HRM_MOB_24_FR_KRN_SYN_12_device_limit_is_set_by_provisioning_refuses_when_unset_or_reached_and_never_counts_revoked_phones()
    {
        // A new customer is provisioned with three phones per person (open point 1, R-631).
        Assert.Equal("3", await ScalarAsync<string>("select value::text from cfg.setting_values where setting_key = 'iam.device.max_per_user' and layer = 'tenant'"));
        var (user, name) = await PersonAsync();

        var restore = await SettingAsync("iam.device.max_per_user", "0");
        try
        {
            var unset = await MobileSignInAsync(name, NewInstall());
            Assert.Equal(HttpStatusCode.Forbidden, unset.Status);
            Assert.Equal("errors.iam.device.limit_not_set", unset.Text("title"));
            Assert.Equal(0L, await h.CountAsync(C, "select count(*) from iam.sessions where user_id = $1 and device_id is not null", Ct, user));

            await SettingAsync("iam.device.max_per_user", "1");
            var first = NewInstall();
            var one = await MobileSignInAsync(name, first);
            Assert.Equal(HttpStatusCode.OK, one.Status);
            var second = await MobileSignInAsync(name, NewInstall());
            Assert.Equal(HttpStatusCode.Forbidden, second.Status);
            Assert.Equal("errors.iam.device.limit_reached", second.Text("title"));
            Assert.Equal(HttpStatusCode.OK, (await MobileSignInAsync(name, first)).Status); // the registered phone signs in again

            // A revoked phone does not count: after revoking it, a new phone registers.
            Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/me/devices/{DeviceOf(one.Text("accessToken")!)}/revoke", new { reason = "lost" }, (await h.SignInAsync(C, name, IdentityHarness.Password, Ct)).Text("accessToken"), Ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await MobileSignInAsync(name, NewInstall())).Status);
        }
        finally
        {
            await restore();
            await ExecAsync("insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by) values ($1, 'iam.device.max_per_user', 'tenant', null, '3'::jsonb, now(), $2, now(), $2)",
                Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-11")]
    public async Task S191_FR_HRM_SSP_11_the_policy_answer_names_the_card_order_of_the_persons_role_and_none_without_a_set_up()
    {
        var (user, name) = await PersonAsync();
        var signIn = await MobileSignInAsync(name, NewInstall());
        var access = signIn.Text("accessToken")!;
        var before = await h.GetAsync(C, "/api/kernel/mobile/policy", access, Ct);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(before.Body).RootElement.GetProperty("widgetOrder").ValueKind);

        var (role, system) = (Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        await ExecAsync("insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Cards\"}', 'tenant', now(), $3, now(), $3)", role, "cards_" + Guid.NewGuid().ToString("N")[..8], system);
        await ExecAsync("insert into iam.user_roles (id, user_id, role_id, reason, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, 'test', $4, now(), $5, now(), $5)", Guid.CreateVersion7(), user, role, DateOnly.FromDateTime(h.Clock.UtcNow.UtcDateTime).AddDays(-1), system);
        await ExecAsync("insert into cfg.home_layouts (id, role_id, position, tiles, cards, links, created_at, created_by, updated_at, updated_by) values ($1, $2, 1, '[]', '[{\"id\":\"leave_balance\",\"shown\":true},{\"id\":\"notifications\",\"shown\":false},{\"id\":\"check_in\",\"shown\":true}]', '[]', now(), $3, now(), $3)", Guid.CreateVersion7(), role, system);

        var after = await h.GetAsync(C, "/api/kernel/mobile/policy", access, Ct);
        var answer = JsonDocument.Parse(after.Body).RootElement;
        Assert.Equal(["leave_balance", "check_in"], answer.GetProperty("widgetOrder").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["notifications"], answer.GetProperty("hiddenWidgets").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task FR_HRM_MOB_28_OFF_12_MSEC_04_revoke_refuses_every_request_at_once_sends_the_wipe_and_the_phone_confirms_it_once()
    {
        var (user, name) = await PersonAsync();
        var signIn = await MobileSignInAsync(name, NewInstall());
        var access = signIn.Text("accessToken")!;
        var refresh = signIn.Text("refreshToken")!;
        var device = DeviceOf(access);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(C, "/api/kernel/mobile/policy", access, Ct)).Status);

        // An administrator revokes the phone: the very next request with the still-valid access token is refused with the wipe answer.
        var revoke = await h.PostAsync(C, $"/api/iam/devices/{device}/revoke", new { reason = "phone stolen" }, h.AdminToken(C), Ct);
        Assert.True(revoke.Status == HttpStatusCode.NoContent, revoke.Body);
        var refused = await h.GetAsync(C, "/api/kernel/mobile/policy", access, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
        Assert.Equal("errors.iam.device.wipe_required", refused.Text("title"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetAsync(C, "/api/kernel/me", access, Ct)).Status); // every endpoint, not only the mobile ones

        // The refresh says wipe too; the phone confirms with the same token, once.
        var refreshAnswer = await h.RefreshAsync(C, refresh, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refreshAnswer.Status);
        Assert.Equal("errors.iam.device.wipe_required", refreshAnswer.Text("title"));
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = refresh }, ct: Ct)).Status);
        Assert.NotNull(await ScalarAsync<object>("select wipe_confirmed_at from iam.devices where id = $1", device));
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = refresh }, ct: Ct)).Status);
        var afterWipe = await h.RefreshAsync(C, refresh, Ct);
        Assert.Equal("errors.auth.sign_in_failed", afterWipe.Text("title")); // the token no longer works for anything

        // A wrong or another person's token never confirms anything.
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = Guid.NewGuid().ToString("N") + ".x" + new string('a', 40) }, ct: Ct)).Status);

        // The same installation is refused at sign-in; the history holds the revoke and the confirmation (MSEC-13).
        Assert.Equal("errors.iam.device.revoked", (await MobileSignInAsync(name, await InstallOfAsync(device))).Text("title"));
        var events = await EventsOfAsync(device);
        Assert.Contains("iam.device.revoked", events);
        Assert.Contains("iam.device.wipe_confirmed", events);
        Assert.Equal("revoked", await ScalarAsync<string>("select trust_state from iam.devices where id = $1", device));
        Assert.Equal(0L, await h.CountAsync(C, "select count(*) from iam.sessions where device_id = $1 and revoked_at is null", Ct, device));
        Assert.True(await h.CountAsync(C, "select count(*) from aud.change_log where entity_type = 'iam.devices' and entity_id = $1", Ct, device) >= 2); // the phone's own history
        _ = user;
    }

    /// <summary>
    /// G24 (R-3861, R-3862): the sign-in of a person who left is limited. Every session ends, the phone erases, the app is refused and says where to go, and the web page lets them in with the same password.
    /// </summary>
    [Fact]
    public async Task G24_FR_HRM_MSEC_08_FR_KRN_IAM_10_a_leavers_phone_is_erased_and_only_a_browser_signs_them_in()
    {
        var (user, name, browser) = await h.ActiveUserAsync(C, Ct);
        var install = NewInstall();
        var phone = await MobileSignInAsync(name, install);
        Assert.Equal(HttpStatusCode.OK, phone.Status);
        await using (var c = await h.OwnerAsync(C, Ct))
        {
            // A browser this person let be remembered: it no longer spares them the second factor.
            await using var remembered = new Npgsql.NpgsqlCommand("""
                insert into iam.trusted_devices (id, user_id, token_hash, label, expires_at, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, 'Edge', now() + interval '10 days', now(), $4, now(), $4)
                """, c) { Parameters = { new() { Value = Guid.CreateVersion7() }, new() { Value = user }, new() { Value = Guid.NewGuid().ToString("N") }, new() { Value = BaselineSeed.SystemUserId } } };
            await remembered.ExecuteNonQueryAsync(Ct);
        }

        ResolvedTenant tenant;
        await using (var cp = new Npgsql.NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await TenantDirectory.FindByCodeAsync(cp, C, Ct))!;
        }

        await using (var scope = h.App.Services.CreateAsyncScope())
        {
            var source = await h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
            var licence = await h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, source, Ct);
            scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, source, licence);
            var leavers = new LeaverAccess(scope.ServiceProvider.GetRequiredService<ITenantConnectionProvider>(), h.Clock, new Asker(BaselineSeed.SystemUserId)); // as the daily job does it
            var until = DateOnly.FromDateTime(h.Clock.UtcNow.UtcDateTime).AddDays(20);
            Assert.Equal(LeaverAccessOutcome.Limited, await leavers.LimitAsync(user, until, "TEST", Ct));
            Assert.Equal(LeaverAccessOutcome.AlreadyLimited, await leavers.LimitAsync(user, until, "TEST", Ct));
            Assert.Equal((until, true), await leavers.StateAsync(user, Ct) is { } state ? (state.Until, state.Open) : default);
        }

        Assert.Equal((0L, 1L), (await h.CountAsync(C, "select count(*) from iam.trusted_devices where user_id = $1 and revoked_at is null", Ct, user), await h.CountAsync(C, "select count(*) from iam.trusted_devices where user_id = $1", Ct, user)));

        // The old sessions: the browser's cannot be renewed and its token ends at the next request (X2, R-3342), so the page asks for a new sign-in; the phone is told to erase.
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.RefreshAsync(C, browser.Text("refreshToken")!, Ct)).Status);
        Assert.Equal("errors.iam.session.ended", (await h.GetAsync(C, "/api/iam/me/sessions", browser.Text("accessToken"), Ct)).Text("title"));
        Assert.Equal("errors.iam.device.wipe_required", (await h.GetAsync(C, "/api/iam/me/devices", phone.Text("accessToken"), Ct)).Text("title"));

        // The app: the same phone is told about the erase first, another one where to go.
        Assert.StartsWith("errors.iam.device.", (await MobileSignInAsync(name, install)).Text("title"), StringComparison.Ordinal);
        var other = await MobileSignInAsync(name, NewInstall());
        Assert.Equal("errors.user.leaver_browser_only", other.Text("title"));
        Assert.Equal(0L, await h.CountAsync(C, "select count(*) from iam.sessions where user_id = $1 and revoked_at is null", Ct, user));

        // The web page: the same password; a renewed session stays limited.
        var again = await h.SignInAsync(C, name, IdentityHarness.Password, Ct);
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
        var renewed = await h.RefreshAsync(C, again.Text("refreshToken")!, Ct);
        Assert.Equal(HttpStatusCode.OK, renewed.Status);
        Assert.Equal("errors.user.leaver_closed", (await h.GetAsync(C, "/api/iam/me/sessions", renewed.Text("accessToken"), Ct)).Text("title"));
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, "/api/iam/auth/sign-out", null, renewed.Text("accessToken"), Ct)).Status);
        Assert.Contains("iam.user_access_limited", await h.EventsAsync(C, user, Ct));
    }

    [Fact]
    public async Task FR_KRN_SYN_12_MSEC_08_a_blocked_phone_is_refused_on_every_request_and_its_session_ends()
    {
        var (_, name) = await PersonAsync();
        var signIn = await MobileSignInAsync(name, NewInstall());
        var access = signIn.Text("accessToken")!;
        var device = DeviceOf(access);
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{device}/block", new { reason = "check" }, h.AdminToken(C), Ct)).Status);

        var refused = await h.GetAsync(C, "/api/iam/me/devices", access, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal("errors.iam.device.blocked", refused.Text("title"));
        Assert.Equal("errors.iam.device.blocked", (await h.RefreshAsync(C, signIn.Text("refreshToken")!, Ct)).Text("title"));
        Assert.Equal("errors.iam.device.blocked", (await MobileSignInAsync(name, await InstallOfAsync(device))).Text("title"));

        // Trusting it again lets a new sign-in in; the old session stays ended. A reason is required.
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync(C, $"/api/iam/devices/{device}/trust", new { }, h.AdminToken(C), Ct)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{device}/trust", new { reason = "checked" }, h.AdminToken(C), Ct)).Status);
        Assert.Equal("errors.iam.session.ended", (await h.GetAsync(C, "/api/iam/me/devices", access, Ct)).Text("title"));
        Assert.Equal(HttpStatusCode.OK, (await MobileSignInAsync(name, await InstallOfAsync(device))).Status);
    }

    [Fact]
    public async Task FR_KRN_IAM_19_MOB_26_a_reused_refresh_token_ends_the_phone_session_and_its_next_request_is_refused()
    {
        var (_, name) = await PersonAsync();
        var install = NewInstall();
        var signIn = await MobileSignInAsync(name, install);
        var first = signIn.Text("refreshToken")!;
        var rotated = await PhoneRefreshAsync(first, install);
        Assert.Equal(HttpStatusCode.OK, rotated.Status);
        var access = rotated.Text("accessToken")!;
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(C, "/api/iam/me/devices", access, Ct)).Status);

        // The token replaced by the rotation comes back: the session ends, and the phone's still-valid access token is refused on its next request.
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.RefreshAsync(C, first, Ct)).Status);
        var refused = await h.GetAsync(C, "/api/iam/me/devices", access, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
        Assert.Equal("errors.iam.session.ended", refused.Text("title"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.RefreshAsync(C, rotated.Text("refreshToken")!, Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_MOB_25_MOB_61_MOB_81_pending_phones_are_refused_trusted_functions_and_step_up_guards_payslips_and_bank_details()
    {
        var restore = await SettingAsync("iam.device.new_device", "\"approval\"");
        try
        {
            var (user, name) = await PersonAsync();
            var signIn = await MobileSignInAsync(name, NewInstall());
            Assert.Equal(HttpStatusCode.OK, signIn.Status); // a pending phone signs in
            var access = signIn.Text("accessToken")!;
            var device = DeviceOf(access);
            Assert.Equal("pending", await ScalarAsync<string>("select trust_state from iam.devices where id = $1", device));

            // A function that needs a trusted phone is refused before the endpoint runs; a browser session is not affected.
            var payslip = $"/api/hrm/payslips/{Guid.NewGuid()}";
            var bank = $"/api/hrm/bank-accounts/{Guid.NewGuid()}/reveal";
            Assert.Equal("errors.iam.device.not_trusted", (await h.GetAsync(C, payslip, access, Ct)).Text("title"));
            Assert.Equal("errors.iam.device.not_trusted", (await h.GetAsync(C, bank, access, Ct)).Text("title"));
            var browser = (await h.SignInAsync(C, name, IdentityHarness.Password, Ct)).Text("accessToken");
            Assert.NotEqual("errors.iam.device.not_trusted", (await h.GetAsync(C, payslip, browser, Ct)).Text("title"));

            // Review S1.61a M1: every other door to the same data is closed too: the own payslip list (it carries each net), the payment-line and statutory
            // registration reveals, and the payslip PDFs through the general file routes (the payslip owner is a gated attachment owner). A browser passes each.
            var payslipFiles = $"/api/doc/attachments?ownerType=hrm.pay_results&ownerId={Guid.NewGuid()}";
            foreach (var path in new[] { "/api/hrm/my/payslips", $"/api/hrm/payment-lines/{Guid.NewGuid()}/reveal", $"/api/hrm/statutory-registrations/{Guid.NewGuid()}/reveal", payslipFiles })
            {
                var refusedPath = await h.GetAsync(C, path, access, Ct);
                Assert.True(refusedPath.Status == HttpStatusCode.Forbidden && refusedPath.Text("title") == "errors.iam.device.not_trusted", path + ": " + refusedPath.Body);
                Assert.NotEqual("errors.iam.device.not_trusted", (await h.GetAsync(C, path, browser, Ct)).Text("title"));
            }

            // Nobody trusts their own phone (FR-XM-32); an administrator does.
            var own = await h.PostAsync(C, $"/api/iam/devices/{device}/trust", new { reason = "mine" }, fx.Token(C, user: user), Ct);
            Assert.Equal(HttpStatusCode.Forbidden, own.Status);
            Assert.Equal("errors.iam.device.own_device", own.Text("title"));
            Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{device}/trust", new { reason = "known phone" }, h.AdminToken(C), Ct)).Status);

            // Trusted now, the listed actions ask for a step-up (password proven again) and stay open for iam.step_up.minutes.
            var required = await h.GetAsync(C, payslip, access, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, required.Status);
            Assert.Equal("errors.iam.step_up.required", required.Text("title"));
            Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync(C, "/api/iam/step-up", new { currentPassword = "wrong-password" }, access, Ct)).Status);
            var stepUp = await h.PostAsync(C, "/api/iam/step-up", new { currentPassword = IdentityHarness.Password }, access, Ct);
            Assert.True(stepUp.Status == HttpStatusCode.OK, stepUp.Body);
            Assert.Contains("hrm.payslip.view", stepUp.Json.GetProperty("actions").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync(C, payslip, access, Ct)).Status); // past the gate: the payslip does not exist
            Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync(C, bank, access, Ct)).Status);
            // Six minutes later (the step-up is moved back: the access token's own life is checked on the machine's clock) it is asked again.
            await ExecAsync("update iam.sessions set step_up_at = step_up_at - interval '6 minutes' where id = $1", Guid.Parse(signIn.Text("sessionId")!));
            Assert.Equal("errors.iam.step_up.required", (await h.GetAsync(C, payslip, access, Ct)).Text("title"));

            // A browser session has nothing to step up.
            Assert.Equal("errors.iam.step_up.not_mobile", (await h.PostAsync(C, "/api/iam/step-up", new { currentPassword = IdentityHarness.Password }, browser, Ct)).Text("title"));
            Assert.Contains("iam.step_up_granted", await EventsOfAsync(device));
        }
        finally
        {
            await restore();
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    public async Task FR_HRM_MSEC_09_MOB_81_R2626_what_leaves_as_a_file_asks_a_phone_what_the_page_with_the_same_values_asks()
    {
        var restore = await SettingAsync("iam.device.new_device", "\"approval\"");
        try
        {
            var (user, name) = await PersonAsync();
            var signIn = await MobileSignInAsync(name, NewInstall());
            var phone = signIn.Text("accessToken")!;
            var browser = (await h.SignInAsync(C, name, IdentityHarness.Password, Ct)).Text("accessToken")!;
            var company = Guid.CreateVersion7();
            await ExecAsync("""
                insert into org.companies (id, code, name_i18n, legal_name, country_code, base_currency_code, default_language, cost_center_model, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, '{"en":"Phone files"}', 'Phone files', 'PK', 'PKR', 'en', 'none', 'active', now(), $3, now(), $3)
                """, company, "PF" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), BaselineSeed.SystemUserId);

            // Finished exports of the person: one of a table with a salary field (although only its code was chosen), one without pay.
            async Task<Guid> ExportAsync(string source)
            {
                var id = Guid.CreateVersion7();
                await ExecAsync("""
                    insert into itg.export_jobs (id, company_id, entity_type, filter, format, status, sensitive_classes, finished_at, expires_at, file_name, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, '{"query":{},"columns":[{"field":"code","label":"Code"}]}', 'csv', 'done', '{}', $4, $4 + interval '1 day', 'x.csv', $4, $5, $4, $5)
                    """, id, company, source, h.Clock.UtcNow, user);
                return id;
            }

            var pay = await ExportAsync("hrm.pay_groups");
            var runs = await ExportAsync("hrm.pay_runs");
            var events = await ExportAsync("itg.accounting_events");
            var plain = await ExportAsync("org.branches");
            var copy = Guid.CreateVersion7();
            await ExecAsync("""
                insert into itg.portable_exports (id, requested_by, approved_by, request_id, reason, manifest, manifest_sha256, parts, expires_at, finished_at, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $1, 'leaving', '{}', 'x', jsonb_build_array(jsonb_build_object('Name', 'a.zip', 'Size', 1, 'Sha256', 'x', 'FileId', $1::text)), $4 + interval '1 day', $4, 'done', $4, $2, $4, $2)
                """, copy, user, BaselineSeed.SystemUserId, h.Clock.UtcNow);

            // Uploaded files, through the product: pay inputs, employees (identity numbers) and holidays.
            async Task<Guid> BatchAsync(string type)
            {
                var template = await ScalarAsync<Guid>("select id from itg.import_templates where code = $1", "default." + type);
                var empty = await h.GetAsync(C, $"/api/itg/imports/templates/{template}/file?format=csv", browser, Ct); // the type's own headings
                using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(C), browser);
                using var form = new MultipartFormDataContent { { new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(empty.Body)), "file", "rows.csv" }, { new StringContent(template.ToString()), "templateId" } };
                using var response = await client.PostAsync(new Uri("/api/itg/imports/batches", UriKind.Relative), form, Ct);
                var body = await response.Content.ReadAsStringAsync(Ct);
                Assert.True(response.StatusCode == HttpStatusCode.Created, body);
                return System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
            }

            var inputs = await BatchAsync("hrm.pay_inputs");
            var people = await BatchAsync("hrm.employees");
            var holidays = await BatchAsync("holidays");

            // Kept copies of a file exchange: one came from the export with pay, one from the pay inputs.
            var exchange = Guid.CreateVersion7();
            await ExecAsync("""
                insert into itg.file_exchanges (id, company_id, name, direction, content, transport, folder, owner_user_id, file_name, source, format, definition, frequency, run_time, time_zone, next_run_at, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, 'Kept ' || $1, 'outbound', 'export', 'folder', 'out', $3, 'x', 'org.branches', 'csv', '{"query":{},"columns":["code"]}', 'daily', '06:00', 'Asia/Karachi', now() + interval '1 day', 'paused', now(), $3, now(), $3)
                """, exchange, company, user);
            async Task<string> KeptAsync(Guid? export, Guid? batch)
            {
                var id = Guid.CreateVersion7();
                await ExecAsync("""
                    insert into itg.file_exchange_runs (id, exchange_id, owner_user_id, due_at, file_name, archive_file_id, export_id, import_batch_id, status, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, now(), 'x.csv', (select file_id from itg.import_batches where id = $4), $5, $6, 'done', now(), $3, now(), $3)
                    """, id, exchange, user, holidays, (object?)export ?? DBNull.Value, (object?)batch ?? DBNull.Value);
                return $"/api/itg/file-exchanges/{exchange}/runs/{id}/file";
            }

            string[] asked =
            [
                $"/api/itg/exports/{pay}/download", $"/api/itg/portable-exports/{copy}/parts/1", $"/api/itg/imports/batches/{inputs}/errors.csv", $"/api/itg/imports/batches/{people}/errors.csv",
                await KeptAsync(pay, null), await KeptAsync(null, inputs), "/api/aud/changes", "/api/aud/changes?entityType=hrm.pay_groups", "/api/aud/export",
                // R-2683: the totals of a run have no field class and are asked for all the same.
                $"/api/itg/exports/{runs}/download", "/api/aud/changes?entityType=hrm.pay_runs", $"/api/aud/history/hrm.pay_runs/{Guid.NewGuid()}", "/api/hrm/pay-runs/", $"/api/hrm/pay-runs/{Guid.NewGuid()}",
                // R-2691: a journal event may be one person's loan.
                "/api/itg/accounting-events/", $"/api/itg/accounting-events/{Guid.NewGuid()}", "/api/itg/journal-exports/", $"/api/itg/exports/{events}/download", $"/api/hrm/journals/waiting?companyId={company}",
            ];
            string[] free = [$"/api/itg/exports/{plain}/download", $"/api/itg/imports/batches/{holidays}/errors.csv", await KeptAsync(plain, null), await KeptAsync(null, holidays), "/api/aud/changes?entityType=org.branches", $"/api/itg/exports/{pay}"];
            object Start(string source) => new { source, format = "csv", companyId = company, columns = new[] { new { field = "code", label = "Code" } } };

            async Task AllAsync(string? refusal)
            {
                foreach (var path in asked)
                {
                    var answer = await h.GetAsync(C, path, phone, Ct);
                    Assert.True(refusal is null ? answer.Status != HttpStatusCode.Forbidden : answer.Status == HttpStatusCode.Forbidden && answer.Text("title") == refusal, $"{path}: {answer.Status}");
                    var web = await h.GetAsync(C, path, browser, Ct);
                    Assert.True(web.Status != HttpStatusCode.Forbidden, $"{path}: {web.Status}"); // a browser is never asked (R-636)
                }

                foreach (var path in free)
                {
                    var answer = await h.GetAsync(C, path, phone, Ct);
                    Assert.True(answer.Status != HttpStatusCode.Forbidden, $"{path}: {answer.Status}");
                }

                var before = await ScalarAsync<long>("select count(*) from itg.export_jobs where created_by = $1", user);
                var start = await h.PostAsync(C, "/api/itg/exports", Start("hrm.pay_groups"), phone, Ct);
                Assert.True(refusal is null ? start.Status == HttpStatusCode.Accepted : start.Status == HttpStatusCode.Forbidden && start.Text("title") == refusal, start.Body);
                Assert.Equal(before + (refusal is null ? 1 : 0), await ScalarAsync<long>("select count(*) from itg.export_jobs where created_by = $1", user)); // refused before anything is stored
                Assert.Equal(HttpStatusCode.Accepted, (await h.PostAsync(C, "/api/itg/exports", Start("org.branches"), phone, Ct)).Status);
                Assert.Equal(HttpStatusCode.Accepted, (await h.PostAsync(C, "/api/itg/exports", Start("hrm.pay_groups"), browser, Ct)).Status);
            }

            await AllAsync("errors.iam.device.not_trusted");
            Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{DeviceOf(phone)}/trust", new { reason = "known phone" }, h.AdminToken(C), Ct)).Status);
            await AllAsync("errors.iam.step_up.required");
            Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(C, "/api/iam/step-up", new { currentPassword = IdentityHarness.Password }, phone, Ct)).Status);
            await AllAsync(null);
        }
        finally
        {
            await restore();
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    public async Task FR_HRM_MSEC_09_MOB_81_R2680_every_page_of_pay_is_closed_to_a_phone_that_has_not_passed_the_check_and_to_no_browser()
    {
        var (_, name) = await PersonAsync();
        var phone = (await MobileSignInAsync(name, NewInstall())).Text("accessToken")!; // trusted as shipped, the password not proven again
        var browser = (await h.SignInAsync(C, name, IdentityHarness.Password, Ct)).Text("accessToken")!;
        var pages = Tenancy.Isolation.EndpointInventory.All.Where(e => !e.Generated && e.DeviceGate is not null && e.Pattern.StartsWith("/api/hrm/", StringComparison.Ordinal)).ToList();
        Assert.True(pages.Count > 130, $"only {pages.Count} such addresses were found");
        var wrong = new List<string>();
        foreach (var page in pages)
        {
            var path = System.Text.RegularExpressions.Regex.Replace(page.Pattern, @"\{(\w+)(:\w+)?\}", m => m.Groups[2].Value switch { ":guid" => Guid.NewGuid().ToString(), ":int" => "2026", _ => "x" });
            // A write needs a body it can read to reach the check; the letter's own pages ask only for a letter that states the salary, and there is none here.
            var answer = await PageAsync(page.Method, path, phone);
            if (!(answer.Status == HttpStatusCode.Forbidden && answer.Body.Contains("errors.iam.step_up.required", StringComparison.Ordinal)) && !page.Pattern.StartsWith("/api/hrm/letters/", StringComparison.Ordinal))
            {
                wrong.Add($"phone {page.Key}: {(int)answer.Status} {answer.Body[..Math.Min(120, answer.Body.Length)]}");
            }

            if (page.Method == "GET" && (await PageAsync(page.Method, path, browser)).Body.Contains("errors.iam.", StringComparison.Ordinal))
            {
                wrong.Add("browser " + page.Key);
            }
        }

        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));

        // What the phone app itself opens in the workspaces stays open, the executive figures included (S1.69d).
        foreach (var path in new[] { "/api/hrm/me/functions", "/api/hrm/team/today", "/api/hrm/workspaces/hr", "/api/hrm/workspaces/hr/workforce", "/api/hrm/executive/dashboard", "/api/hrm/executive/definitions", "/api/hrm/executive/map", "/api/wf/inbox/summary" })
        {
            Assert.DoesNotContain("errors.iam.", (await PageAsync("GET", path, phone)).Body, StringComparison.Ordinal);
        }
    }

    private async Task<Answer> PageAsync(string method, string path, string token)
    {
        using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(C), token);
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (method != "GET")
        {
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request, Ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public void FR_HRM_MOB_61_MOB_81_every_reveal_and_payslip_route_asks_the_device_gate()
    {
        // Review S1.61a M1: a later route that reveals a number in full, or serves a payslip, cannot forget the gate (it is found by its endpoint metadata).
        // Review S1.66 M4: every method, not only GET (the candidate identifier is revealed by a POST).
        var endpoints = ((IEndpointRouteBuilder)h.App).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
        var guarded = endpoints.Where(e => e.RoutePattern.RawText!.EndsWith("/reveal", StringComparison.Ordinal)
            || (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true
                && (e.RoutePattern.RawText!.StartsWith("/api/hrm/payslips/", StringComparison.Ordinal) || e.RoutePattern.RawText == "/api/hrm/my/payslips"
                    // S1.68d (R-1210, R-1214): the phone's pay summary and a person's tax certificates are pay data too.
                    || e.RoutePattern.RawText.StartsWith("/api/hrm/me/pay/", StringComparison.Ordinal) || e.RoutePattern.RawText == "/api/hrm/my/tax-certificates"
                    || e.RoutePattern.RawText.StartsWith("/api/hrm/tax-certificates/{id:guid}", StringComparison.Ordinal)))).ToList();
        Assert.True(guarded.Count >= 11, string.Join(", ", guarded.Select(e => e.RoutePattern.RawText)));
        Assert.Contains(guarded, e => e.RoutePattern.RawText == "/api/hrm/me/pay/summary");
        // Review S1.68d M3 (R-1224): the person's own pay figures outside the summary are named one by one, so a later own-pay read cannot forget the gate.
        string[] ownPay =
        [
            "/api/hrm/me/pay/summary", "/api/hrm/my/payslips", "/api/hrm/my/tax-certificates", "/api/hrm/my/rewards", "/api/hrm/my/provident-fund", "/api/hrm/my/benefits", "/api/hrm/me/settlement",
            "/api/hrm/me/tax-declarations", "/api/hrm/pay-results/{id:guid}/tax-explanation", "/api/hrm/loans/{id:guid}/detail", "/api/hrm/expense-claims/{id:guid}/detail",
        ];
        foreach (var route in ownPay)
        {
            var reads = endpoints.Where(e => e.RoutePattern.RawText == route && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true).ToList();
            Assert.True(reads.Count == 1, route + " is not a GET route");
            Assert.True(reads[0].Metadata.GetMetadata<DeviceGateMetadata>()?.FunctionCode == "hrm.payslip.view", route + " does not ask the payslip gate");
        }
        Assert.Contains(guarded, e => e.RoutePattern.RawText == "/api/hrm/recruitment/candidates/{id:guid}/national-id/reveal");
        Assert.All(guarded, e => Assert.True(e.Metadata.GetMetadata<DeviceGateMetadata>() is not null, e.RoutePattern.RawText + " has no device gate"));
        // The payslip files' owner is a gated attachment owner (the refusal itself is shown over HTTP in the step-up test).
        var owner = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "Erp.Hrm.Infrastructure").GetTypes().Single(t => t.Name == "PayslipFileOwner");
        Assert.True(typeof(IAttachmentOwner).IsAssignableFrom(owner) && typeof(IDeviceGatedAttachmentOwner).IsAssignableFrom(owner));
    }

    [Fact]
    public async Task FR_KRN_IAM_19_MOB_26_a_refresh_token_works_only_on_the_installation_it_was_issued_to()
    {
        // Review S1.61a M2: a refresh token copied to another installation, or presented without one, ends the session; the phone's record is not rewritten.
        var (_, name) = await PersonAsync();
        var install = NewInstall();
        var signIn = await MobileSignInAsync(name, install);
        var device = DeviceOf(signIn.Text("accessToken")!);
        var copied = await PhoneRefreshAsync(signIn.Text("refreshToken")!, NewInstall(), model: "Attacker Phone", version: "1.9.0");
        Assert.Equal(HttpStatusCode.Unauthorized, copied.Status);
        Assert.Equal("errors.auth.sign_in_failed", copied.Text("title"));
        Assert.Equal("device_mismatch", await ScalarAsync<string>("select revoked_reason from iam.sessions where id = $1", Guid.Parse(signIn.Text("sessionId")!)));
        Assert.Equal("Pixel Test", await ScalarAsync<string>("select model from iam.devices where id = $1", device));
        Assert.Equal("1.4.0", await ScalarAsync<string>("select app_version from iam.devices where id = $1", device));
        Assert.Contains("iam.device.binding_mismatch", await EventsOfAsync(device));
        Assert.Equal(HttpStatusCode.Unauthorized, (await PhoneRefreshAsync(signIn.Text("refreshToken")!, install)).Status); // the real phone signs in again

        // Without the device object the same: a phone's refresh always names its installation.
        var again = await MobileSignInAsync(name, install);
        var bare = await h.RefreshAsync(C, again.Text("refreshToken")!, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, bare.Status);
        Assert.Equal("device_mismatch", await ScalarAsync<string>("select revoked_reason from iam.sessions where id = $1", Guid.Parse(again.Text("sessionId")!)));

        // The installation it was issued to refreshes.
        var third = await MobileSignInAsync(name, install);
        var ok = await PhoneRefreshAsync(third.Text("refreshToken")!, install, version: "1.5.0");
        Assert.True(ok.Status == HttpStatusCode.OK, ok.Body);
        Assert.Equal("1.5.0", await ScalarAsync<string>("select app_version from iam.devices where id = $1", device));
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("absolute")]
    [InlineData("limit")]
    public async Task FR_HRM_MOB_28_OFF_12_S199_the_last_session_of_a_removed_phone_hears_of_the_wipe_with_its_installation_and_nobody_else(string end)
    {
        var (_, name) = await PersonAsync();
        var install = NewInstall();
        if (end == "absolute")
        {
            h.Clock.Advance(TimeSpan.FromDays(-400)); // both sessions are over their whole life by now
        }

        var earlier = await MobileSignInAsync(name, install);
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var last = await MobileSignInAsync(name, install);
        if (end == "absolute")
        {
            h.Clock.Advance(TimeSpan.FromDays(400));
        }

        var (token, session) = (last.Text("refreshToken")!, Guid.Parse(last.Text("sessionId")!));
        var device = DeviceOf(last.Text("accessToken")!);
        if (end == "idle")
        {
            await ExecAsync("update iam.sessions set last_seen_at = last_seen_at - interval '400 days' where id = $1", session);
        }
        else if (end == "limit")
        {
            await ExecAsync("update iam.sessions set revoked_at = issued_at, revoked_reason = 'concurrent_limit' where id = $1", session);
        }

        // The phone is not removed: a plain failure, as before; the session has ended for its own reason.
        Assert.Equal("errors.auth.sign_in_failed", (await PhoneRefreshAsync(token, install)).Text("title"));
        Assert.NotEqual("device_revoked", await ScalarAsync<string>("select revoked_reason from iam.sessions where id = $1", session));

        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{device}/revoke", new { reason = "lost" }, h.AdminToken(C), Ct)).Status);
        async Task PlainAsync(string refresh, object? phone)
        {
            var answer = await h.PostAsync(C, "/api/iam/auth/refresh", new { refreshToken = refresh, device = phone }, ct: Ct);
            Assert.Equal((HttpStatusCode.Unauthorized, "errors.auth.sign_in_failed"), (answer.Status, answer.Text("title")));
        }

        await PlainAsync(token, Phone(NewInstall()));                             // another installation
        await PlainAsync(token, null);                                           // none named
        await PlainAsync(token[..^4] + "AAAA", Phone(install));                  // another secret
        await PlainAsync(earlier.Text("refreshToken")!, Phone(install));         // an earlier session of the phone
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = token }, ct: Ct)).Status); // nothing to confirm before the phone was told

        Assert.Equal("errors.iam.device.wipe_required", (await PhoneRefreshAsync(token, install)).Text("title"));
        Assert.Equal("errors.iam.device.wipe_required", (await PhoneRefreshAsync(token, install)).Text("title")); // an answer that was lost is given again
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = token }, ct: Ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = token }, ct: Ct)).Status);
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from iam.devices where id = $1 and wipe_confirmed_at is not null", Ct, device));
        await PlainAsync(token, Phone(install)); // confirmed: the token is worth nothing any more
    }

    /// <summary>
    /// The first contact of a phone after the last day of the account brings the erase order, whatever that contact is (R-3181).
    /// No job runs in this test.
    /// </summary>
    [Theory]
    [InlineData("request")]
    [InlineData("refresh")]
    [InlineData("idle")]
    [InlineData("absolute")]
    [InlineData("limit")]
    [InlineData("blocked")]
    [InlineData("locked")]
    public async Task S194b_R3181_FR_HRM_MOB_28_OFF_12_the_first_contact_of_a_phone_after_the_last_day_disables_the_account_and_wipes_the_phone(string contact)
    {
        var (user, name) = await PersonAsync();
        var install = NewInstall();
        if (contact == "absolute")
        {
            h.Clock.Advance(TimeSpan.FromDays(-400));
        }

        var signIn = await MobileSignInAsync(name, install);
        var (token, refresh, session) = (signIn.Text("accessToken")!, signIn.Text("refreshToken")!, Guid.Parse(signIn.Text("sessionId")!));
        var device = DeviceOf(token);
        if (contact == "absolute")
        {
            h.Clock.Advance(TimeSpan.FromDays(400));
        }

        async Task LastDayAsync(int days) =>
            await ExecAsync("update iam.users set access_valid_to = ($2::timestamptz at time zone 'Asia/Karachi')::date + $3 where id = $1", user, h.Clock.UtcNow, days);
        await LastDayAsync(0);
        if (contact == "request")
        {
            Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(C, "/api/iam/me/devices", token, Ct)).Status); // the day itself counts
        }

        switch (contact)
        {
            case "idle":
                await ExecAsync("update iam.sessions set last_seen_at = last_seen_at - interval '400 days' where id = $1", session);
                break;
            case "limit":
                await ExecAsync("update iam.sessions set revoked_at = issued_at, revoked_reason = 'concurrent_limit' where id = $1", session);
                break;
            case "blocked":
                Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{device}/block", new { reason = "looked into" }, h.AdminToken(C), Ct)).Status);
                break;
            case "locked":
                await ExecAsync("update iam.users set status = 'locked' where id = $1", user);
                break;
        }

        // Yesterday was the last day: an administrator entered it now, or midnight passed.
        await LastDayAsync(-1);

        // A token that is not the phone's own changes nothing.
        Assert.Equal("errors.auth.sign_in_failed", (await PhoneRefreshAsync(refresh[..^4] + "AAAA", install)).Text("title"));
        Assert.NotEqual("disabled", await h.StatusAsync(C, user, Ct));

        var first = contact == "request" ? await h.GetAsync(C, "/api/iam/me/devices", token, Ct) : await PhoneRefreshAsync(refresh, install);
        Assert.Equal((HttpStatusCode.Unauthorized, "errors.iam.device.wipe_required"), (first.Status, first.Text("title")));
        Assert.Equal("disabled", await h.StatusAsync(C, user, Ct));
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from iam.outbox_messages where event_type = 'iam.user_status_changed' and aggregate_id = $1 and payload->>'reason' = 'access_end_date'", Ct, user));
        Assert.Equal("errors.iam.device.wipe_required", (await PhoneRefreshAsync(refresh, install)).Text("title")); // an answer that was lost is given again
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = refresh }, ct: Ct)).Status);
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from iam.devices where id = $1 and wipe_confirmed_at is not null", Ct, device));
    }

    [Fact]
    public async Task S194b_R3181_FR_ADM_USR_03_a_date_moved_later_before_the_first_contact_leaves_the_phone_alone_and_the_last_administrator_is_refused_only()
    {
        var (user, name) = await PersonAsync();
        var install = NewInstall();
        var signIn = await MobileSignInAsync(name, install);
        var token = signIn.Text("accessToken")!;
        async Task LastDayAsync(int days) =>
            await ExecAsync("update iam.users set access_valid_to = ($2::timestamptz at time zone 'Asia/Karachi')::date + $3 where id = $1", user, h.Clock.UtcNow, days);
        await LastDayAsync(-1);
        await LastDayAsync(3);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(C, "/api/iam/me/devices", token, Ct)).Status);
        var renewed = await PhoneRefreshAsync(signIn.Text("refreshToken")!, install);
        Assert.Equal(HttpStatusCode.OK, renewed.Status);

        // The only administrator, with a date that only the database lets stand: never disabled, never let in, and the phone keeps its data for when the date is corrected.
        var others = await ScalarAsync<Guid[]>("select coalesce(array_agg(ur.id), '{}') from iam.user_roles ur join iam.roles r on r.id = ur.role_id where r.code = 'tenant_admin' and ur.valid_to is null");
        await GrantRoleAsync(user, "tenant_admin");
        await ExecAsync("update iam.user_roles set valid_to = valid_from + 1 where id = any($1)", (object)others);
        try
        {
            await LastDayAsync(-1);
            Assert.Equal("errors.iam.session.ended", (await h.GetAsync(C, "/api/iam/me/devices", renewed.Text("accessToken")!, Ct)).Text("title"));
            Assert.Equal("errors.auth.sign_in_failed", (await PhoneRefreshAsync(renewed.Text("refreshToken")!, install)).Text("title"));
            Assert.Equal("active", await h.StatusAsync(C, user, Ct));
            await LastDayAsync(1);
            Assert.Equal(HttpStatusCode.OK, (await PhoneRefreshAsync(renewed.Text("refreshToken")!, install)).Status);
        }
        finally
        {
            await ExecAsync("update iam.user_roles set valid_to = null where id = any($1)", (object)others);
        }
    }

    [Fact]
    public async Task FR_HRM_MOB_28_OFF_12_only_a_session_the_revoke_ended_learns_of_the_wipe_and_confirms_it()
    {
        // Review S1.61a M3: a session of the phone that ended before the revoke (here replaced by a later sign-in) never confirms the wipe nor hears of it.
        var (_, name) = await PersonAsync();
        var install = NewInstall();
        var first = await MobileSignInAsync(name, install);
        var second = await MobileSignInAsync(name, install);
        var device = DeviceOf(second.Text("accessToken")!);
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{device}/revoke", new { reason = "lost" }, h.AdminToken(C), Ct)).Status);

        Assert.Equal("errors.auth.sign_in_failed", (await PhoneRefreshAsync(first.Text("refreshToken")!, install)).Text("title"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = first.Text("refreshToken") }, ct: Ct)).Status);
        Assert.Equal(0L, await h.CountAsync(C, "select count(*) from iam.devices where id = $1 and wipe_confirmed_at is not null", Ct, device));

        // The session the revoke ended hears of it and confirms.
        Assert.Equal("errors.iam.device.wipe_required", (await PhoneRefreshAsync(second.Text("refreshToken")!, install)).Text("title"));
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = second.Text("refreshToken") }, ct: Ct)).Status);
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from iam.devices where id = $1 and wipe_confirmed_at is not null", Ct, device));
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from iam.outbox_messages where aggregate_id = $1 and event_type = 'iam.device.wipe_confirmed' and payload ->> 'session' = $2", Ct, device, second.Text("sessionId")!));

        // Re-check R1: a phone blocked while it is looked into and then revoked still learns of the wipe and confirms it with its own token, once.
        var other = NewInstall();
        var held = await MobileSignInAsync(name, other);
        var blocked = DeviceOf(held.Text("accessToken")!);
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{blocked}/block", new { reason = "check" }, h.AdminToken(C), Ct)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{blocked}/revoke", new { reason = "lost" }, h.AdminToken(C), Ct)).Status);
        Assert.Equal("errors.iam.device.wipe_required", (await PhoneRefreshAsync(held.Text("refreshToken")!, other)).Text("title"));
        Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = held.Text("refreshToken") }, ct: Ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostAsync(C, "/api/iam/auth/device-wipe", new { refreshToken = held.Text("refreshToken") }, ct: Ct)).Status);
        Assert.Equal(1L, await h.CountAsync(C, "select count(*) from iam.devices where id = $1 and wipe_confirmed_at is not null", Ct, blocked));
    }

    [Fact]
    public async Task FR_HRM_MOB_25_FR_XM_32_the_administrators_phone_routes_follow_the_real_permissions_scopes_and_field_rules()
    {
        // Review S1.61a M4: the same customer behind a host with the real access engine (the other tests use the allow-all checker).
        await using var real = await fx.StartAppAsync(null, Ct, services =>
        {
            services.RemoveAll<Erp.BuildingBlocks.Domain.Time.IClock>();
            services.AddSingleton<Erp.BuildingBlocks.Domain.Time.IClock>(h.Clock);
            Documents.DocumentTestServices.Register(services, _files);
        }, realAccess: true);
        var r = new IdentityHarness(fx, real, h.Clock);
        var restore = await SettingAsync("iam.device.new_device", "\"approval\"");
        try
        {
            // An employee (business user: no phone permission) has their own list, never the administrators'.
            var (employee, employeeName) = await PersonAsync();
            await GrantRoleAsync(employee, "business_user");
            var employeePhone = await MobileSignInAsync(employeeName, NewInstall(), signals: new { rooted = true });
            var phoneToken = employeePhone.Text("accessToken")!;
            var phone = DeviceOf(phoneToken);
            Assert.Equal(HttpStatusCode.OK, (await r.GetAsync(C, "/api/iam/me/devices", phoneToken, Ct)).Status);
            var employeeToken = fx.Token(C, user: employee);
            Assert.Equal(HttpStatusCode.Forbidden, (await r.GetAsync(C, "/api/iam/devices", employeeToken, Ct)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await r.GetAsync(C, $"/api/iam/devices/{phone}", employeeToken, Ct)).Status);
            foreach (var action in new[] { "trust", "block", "revoke" })
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await r.PostAsync(C, $"/api/iam/devices/{phone}/{action}", new { reason = "x" }, employeeToken, Ct)).Status);
            }

            // A tenant administrator never trusts their own phone (FR-XM-32), and trusts another person's.
            var (admin, adminName) = await PersonAsync();
            await GrantRoleAsync(admin, "tenant_admin");
            var adminPhone = DeviceOf((await MobileSignInAsync(adminName, NewInstall())).Text("accessToken")!);
            var adminToken = fx.Token(C, user: admin);
            var own = await r.PostAsync(C, $"/api/iam/devices/{adminPhone}/trust", new { reason = "mine" }, adminToken, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, own.Status);
            Assert.Equal("errors.iam.device.own_device", own.Text("title"));
            Assert.Contains("rooted", (await r.GetAsync(C, $"/api/iam/devices/{phone}", adminToken, Ct)).Json.GetProperty("riskSignals").EnumerateArray().Select(e => e.GetString()));

            // A role that reads phones only in the scope "own" sees its holder's phones, never the employee's.
            var (narrow, narrowName) = await PersonAsync();
            await GrantRoleAsync(narrow, await OwnScopedReaderRoleAsync());
            var narrowPhone = DeviceOf((await MobileSignInAsync(narrowName, NewInstall())).Text("accessToken")!);
            var narrowToken = fx.Token(C, user: narrow);
            var listed = await r.GetAsync(C, "/api/iam/devices?limit=200", narrowToken, Ct);
            Assert.True(listed.Status == HttpStatusCode.OK, listed.Body);
            Assert.Contains(narrowPhone.ToString(), listed.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(phone.ToString(), listed.Body, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NotFound, (await r.GetAsync(C, $"/api/iam/devices/{phone}", narrowToken, Ct)).Status);

            // The auditor (R-534) reads the phone with its model masked and its risk signals hidden.
            var auditor = Guid.CreateVersion7();
            await ExecAsync("""
                insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $2 || '@example.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
                """, auditor, "aud" + Guid.NewGuid().ToString("N")[..10], BaselineSeed.SystemUserId);
            await GrantRoleAsync(auditor, "auditor");
            var seen = await r.GetAsync(C, $"/api/iam/devices/{phone}", fx.Token(C, user: auditor), Ct);
            Assert.True(seen.Status == HttpStatusCode.OK, seen.Body);
            Assert.NotEqual("Pixel Test", seen.Json.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString() : null);
            Assert.DoesNotContain("rooted", seen.Body, StringComparison.Ordinal);

            // The administrator trusts the employee's phone (the real engine lets the action through).
            Assert.Equal(HttpStatusCode.NoContent, (await r.PostAsync(C, $"/api/iam/devices/{phone}/trust", new { reason = "known phone" }, adminToken, Ct)).Status);
        }
        finally
        {
            await restore();
        }
    }

    private async Task GrantRoleAsync(Guid user, string roleCode) => await GrantRoleAsync(user, await ScalarAsync<Guid>("select id from iam.roles where code = $1 and not is_deleted", roleCode));

    private Task GrantRoleAsync(Guid user, Guid role) => ExecAsync("""
        insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
        values ($1, $2, $3, null, 'test', current_date - 1, now(), $4, now(), $4)
        """, Guid.CreateVersion7(), user, role, BaselineSeed.SystemUserId);

    /// <summary>A customer role holding <c>iam.devices.read</c> with the data scope "own" on the phones.</summary>
    private async Task<Guid> OwnScopedReaderRoleAsync()
    {
        var id = Guid.CreateVersion7();
        await ExecAsync("""
            insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Phone reader"}', 'tenant', now(), $3, now(), $3)
            """, id, "r" + Guid.NewGuid().ToString("N")[..12], BaselineSeed.SystemUserId);
        await ExecAsync("insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = 'iam.devices.read'", id);
        await ExecAsync("insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, 'iam.devices', id from iam.data_scopes where code = 'own'", id);
        return id;
    }

    [Fact]
    public async Task FR_HRM_MOB_25_with_a_second_person_trusting_a_phone_waits_and_another_administrator_approves_it()
    {
        var restore = await SettingAsync("iam.device.trust_needs_second_person", "true");
        var restoreNew = await SettingAsync("iam.device.new_device", "\"approval\"");
        try
        {
            var (_, name) = await PersonAsync();
            var device = DeviceOf((await MobileSignInAsync(name, NewInstall())).Text("accessToken")!);
            var maker = await AdminAsync();
            var checker = await AdminAsync();
            var held = await h.PostAsync(C, $"/api/iam/devices/{device}/trust", new { reason = "known phone" }, fx.Token(C, user: maker), Ct);
            Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
            var request = held.Json.GetProperty("requestId").GetGuid();
            Assert.Equal("pending", await ScalarAsync<string>("select trust_state from iam.devices where id = $1", device));
            Assert.Equal(request, (await h.GetAsync(C, $"/api/iam/devices/{device}", h.AdminToken(C), Ct)).Json.GetProperty("pendingTrustRequestId").GetGuid());

            Assert.Equal(HttpStatusCode.Forbidden, (await h.PostAsync(C, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, fx.Token(C, user: maker), Ct)).Status);
            var approved = await h.PostAsync(C, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, fx.Token(C, user: checker), Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
            Assert.Equal("trusted", await ScalarAsync<string>("select trust_state from iam.devices where id = $1", device));
            Assert.Equal(checker, await ScalarAsync<Guid>("select trust_decided_by from iam.devices where id = $1", device));
        }
        finally
        {
            await restore();
            await restoreNew();
        }
    }

    /// <summary>X2 (R-3344): a block ends a request to trust the phone that waits; a request older than the last decision about the phone is refused, a later one is decided as always.</summary>
    [Trait("Requirement", "FR-HRM-MOB-28")]
    [Fact]
    public async Task X2_R3344_a_block_stands_against_every_earlier_request_to_trust_the_phone()
    {
        var restore = await SettingAsync("iam.device.trust_needs_second_person", "true");
        var restoreNew = await SettingAsync("iam.device.new_device", "\"approval\"");
        try
        {
            var (_, name) = await PersonAsync();
            var device = DeviceOf((await MobileSignInAsync(name, NewInstall())).Text("accessToken")!);
            var (maker, checker) = (await AdminAsync(), await AdminAsync());
            async Task<Guid> AskAsync() => (await h.PostAsync(C, $"/api/iam/devices/{device}/trust", new { reason = "known phone" }, fx.Token(C, user: maker), Ct)).Json.GetProperty("requestId").GetGuid();
            Task<Answer> ApproveAsync(Guid request) => h.PostAsync(C, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, fx.Token(C, user: checker), Ct);
            Task<string> StateAsync() => ScalarAsync<string>("select trust_state from iam.devices where id = $1", device);

            var early = await AskAsync();
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(HttpStatusCode.NoContent, (await h.PostAsync(C, $"/api/iam/devices/{device}/block", new { reason = "lost" }, fx.Token(C, user: checker), Ct)).Status);
            Assert.Equal("expired", await ScalarAsync<string>("select status from iam.maker_checker_requests where id = $1", early));
            Assert.NotEqual(HttpStatusCode.OK, (await ApproveAsync(early)).Status);

            // The approval asks the times itself, whatever the state of the request.
            await ExecAsync("update iam.maker_checker_requests set status = 'pending' where id = $1", early);
            var refused = await ApproveAsync(early);
            Assert.True(refused.Status is HttpStatusCode.Conflict or HttpStatusCode.BadRequest && refused.Text("title") == "errors.iam.device.request_outdated", refused.Status + refused.Body);
            Assert.Equal("blocked", await StateAsync());
            await ExecAsync("update iam.maker_checker_requests set status = 'expired' where id = $1", early);

            h.Clock.Advance(TimeSpan.FromMinutes(1));
            var approved = await ApproveAsync(await AskAsync());
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
            Assert.Equal("trusted", await StateAsync());
        }
        finally
        {
            await restore();
            await restoreNew();
        }
    }

    /// <summary>X2 (R-3770, R-3779): on a phone too the automatic lock leaves the person at work, and an administrator's lock ends the session at the next request.</summary>
    [Trait("Requirement", "FR-HRM-MOB-28")]
    [Fact]
    public async Task X2_R3770_wrong_passwords_leave_a_phone_at_work_and_an_administrators_lock_ends_its_session()
    {
        var (user, name) = await PersonAsync();
        var token = (await MobileSignInAsync(name, NewInstall())).Text("accessToken")!;
        Task<Answer> AskAsync() => h.GetAsync(C, "/api/iam/me/devices", token, Ct);
        Assert.Equal(HttpStatusCode.OK, (await AskAsync()).Status);
        for (var i = 0; i < 5; i++)
        {
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            await MobileSignInAsync(name, NewInstall(), password: "Wrong-Password-1");
        }

        Assert.Equal("locked", await ScalarAsync<string>("select status from iam.users where id = $1", user));
        Assert.Equal(HttpStatusCode.OK, (await AskAsync()).Status);
        await ExecAsync("update iam.user_credentials set locked_until = null, failed_attempts = 0 where user_id = $1", user); // the same word without an end is an administrator's lock
        Assert.Equal(HttpStatusCode.Unauthorized, (await AskAsync()).Status);
    }

    /// <summary>X2 (R-3772, R-3779): a block or a removal of a phone and the approval of a request to trust it take the same order, so both are answered; a removal ends the waiting request too.</summary>
    [Trait("Requirement", "FR-HRM-MOB-28")]
    [Theory]
    [InlineData("block", "blocked")]
    [InlineData("revoke", "revoked")]
    public async Task X2_R3772_a_decision_about_a_phone_and_an_approval_at_the_same_moment_are_both_answered(string decision, string state)
    {
        var restore = await SettingAsync("iam.device.trust_needs_second_person", "true");
        var restoreNew = await SettingAsync("iam.device.new_device", "\"approval\"");
        try
        {
            var (maker, checker) = (await AdminAsync(), await AdminAsync());
            async Task<(Guid Device, Guid Request)> WaitingAsync()
            {
                var (_, name) = await PersonAsync(); // a person each: a blocked phone still counts towards the number of phones
                var device = DeviceOf((await MobileSignInAsync(name, NewInstall())).Text("accessToken")!);
                var asked = await h.PostAsync(C, $"/api/iam/devices/{device}/trust", new { reason = "known phone" }, fx.Token(C, user: maker), Ct);
                h.Clock.Advance(TimeSpan.FromSeconds(1));
                return (device, asked.Json.GetProperty("requestId").GetGuid());
            }

            Task<Answer> DecideAsync(Guid device) => h.PostAsync(C, $"/api/iam/devices/{device}/{decision}", new { reason = "lost" }, fx.Token(C, user: maker), Ct);

            // Held here as an approval holds it: the request first. The other decision waits for it and holds no phone meanwhile.
            var (first, request) = await WaitingAsync();
            await using (var c = await h.OwnerAsync(C, Ct))
            await using (var tx = await c.BeginTransactionAsync(Ct))
            {
                async Task SqlAsync(string sql, Guid id)
                {
                    await using var command = new Npgsql.NpgsqlCommand(sql, c, tx) { Parameters = { new() { Value = id } } };
                    await command.ExecuteNonQueryAsync(Ct);
                }

                await SqlAsync("select 1 from iam.maker_checker_requests where id = $1 for update", request);
                var other = DecideAsync(first);
                await using var server = new Npgsql.NpgsqlConnection(fx.AdminConnectionString); // who waits for a lock is shown to the server's administrator
                await server.OpenAsync(Ct);
                while (await TenancyFixture.CountAsync(server, "select count(*) from pg_stat_activity where datname = $1 and wait_event_type = 'Lock'", Ct, c.Database) == 0)
                {
                    Assert.False(other.IsCompleted, "the decision did not wait for the request");
                    await Task.Delay(20, Ct);
                }

                await SqlAsync("select 1 from iam.devices where id = $1 for update nowait", first);
                await tx.CommitAsync(Ct);
                Assert.Equal(HttpStatusCode.NoContent, (await other).Status);
            }

            Assert.Equal("expired", await ScalarAsync<string>("select status from iam.maker_checker_requests where id = $1", request));

            // And both for real, several times.
            for (var i = 0; i < 8; i++)
            {
                var (device, waiting) = await WaitingAsync();
                var approve = h.PostAsync(C, $"/api/iam/maker-checker-requests/{waiting}/approve", new { reason = "agreed" }, fx.Token(C, user: checker), Ct);
                var answers = await Task.WhenAll(approve, DecideAsync(device));
                Assert.True((int)answers[0].Status < 500, answers[0].Body);
                Assert.True(answers[1].Status == HttpStatusCode.NoContent, answers[1].Status + answers[1].Body);
                Assert.Equal(state, await ScalarAsync<string>("select trust_state from iam.devices where id = $1", device));
            }
        }
        finally
        {
            await restore();
            await restoreNew();
        }
    }

    /// <summary>
    /// G22 (A22): a phone without a waiting request answers "none", not the empty id. Until then the page took every phone for one whose request waits, and nobody could
    /// approve a new phone or let a blocked one in again. The page is tested with this very answer.
    /// </summary>
    [Fact]
    public async Task G22_FR_KRN_SYN_12_FR_HRM_MOB_25_MOB_28_only_a_phone_whose_trust_request_waits_names_a_request()
    {
        var restore = await SettingAsync("iam.device.trust_needs_second_person", "true");
        var restoreNew = await SettingAsync("iam.device.new_device", "\"approval\"");
        try
        {
            var (user, name) = await PersonAsync();
            var maker = fx.Token(C, user: await AdminAsync());
            async Task<Guid> PhoneAsync() => DeviceOf((await MobileSignInAsync(name, NewInstall())).Text("accessToken")!);
            async Task DecideAsync(Guid phone, string decision, HttpStatusCode expected)
            {
                var answer = await h.PostAsync(C, $"/api/iam/devices/{phone}/{decision}", new { reason = "checked with the person" }, maker, Ct);
                Assert.True(answer.Status == expected, answer.Body);
            }

            await DecideAsync(await PhoneAsync(), "revoke", HttpStatusCode.NoContent);
            await DecideAsync(await PhoneAsync(), "trust", HttpStatusCode.Accepted);
            var blocked = await PhoneAsync();
            await DecideAsync(blocked, "block", HttpStatusCode.NoContent);
            var waiting = await PhoneAsync();

            var list = (await h.GetAsync(C, $"/api/iam/devices?userId={user}&limit=200", maker, Ct)).Json;
            static bool Waits(JsonElement d) => d.GetProperty("pendingTrustRequestId").ValueKind == JsonValueKind.String;
            var sorted = list.GetProperty("items").EnumerateArray().OrderBy(d => d.GetProperty("trustState").GetString(), StringComparer.Ordinal).ThenBy(Waits).ToList(); // ids made in one moment have no order
            Assert.Equal([("blocked", false), ("pending", false), ("pending", true), ("revoked", false)], sorted.Select(d => (d.GetProperty("trustState").GetString()!, Waits(d))));
            Web.WebAnswers.Same("phones", JsonSerializer.SerializeToElement(new { items = sorted, next = list.GetProperty("next") }), "trustState");

            // One phone by itself says the same, and both a waiting and a blocked phone can be trusted.
            Assert.Equal(JsonValueKind.Null, (await h.GetAsync(C, $"/api/iam/devices/{waiting}", maker, Ct)).Json.GetProperty("pendingTrustRequestId").ValueKind);
            await SettingAsync("iam.device.trust_needs_second_person", "false");
            await DecideAsync(waiting, "trust", HttpStatusCode.NoContent);
            await DecideAsync(blocked, "trust", HttpStatusCode.NoContent);
            Assert.Equal(2L, await ScalarAsync<long>("select count(*) from iam.devices where user_id = $1 and trust_state = 'trusted'", user));
        }
        finally
        {
            await restore();
            await restoreNew();
        }
    }

    [Fact]
    public async Task FR_KRN_SYN_09_MOB_08_INT_11_an_app_below_the_lowest_version_is_refused_at_sign_in_refresh_and_on_every_request()
    {
        var (_, name) = await PersonAsync();
        var install = NewInstall();
        var signIn = await MobileSignInAsync(name, install, "1.4.0");
        var access = signIn.Text("accessToken")!;
        var restore = await SettingAsync("itg.mobile.min_version.android", "\"1.10.0\"");
        try
        {
            // Checked before the password: an old app costs no password try (wrong password, still 426 with the lowest version).
            var old = await MobileSignInAsync(name, NewInstall(), "1.9.9", password: "not-the-password");
            Assert.Equal((HttpStatusCode)426, old.Status);
            Assert.Equal("errors.iam.device.update_required", old.Text("title"));
            Assert.Equal("1.10.0", old.Text("minVersion"));
            Assert.Equal((HttpStatusCode)426, (await h.GetAsync(C, "/api/iam/me/devices", access, Ct)).Status);
            var stale = await h.PostAsync(C, "/api/iam/auth/refresh", new { refreshToken = signIn.Text("refreshToken"), device = Phone(install, "1.4.0") }, ct: Ct);
            Assert.Equal((HttpStatusCode)426, stale.Status);

            // The updated app refreshes with the same token (the session was kept) and is served again; the policy answer says what to do.
            var updated = await h.PostAsync(C, "/api/iam/auth/refresh", new { refreshToken = signIn.Text("refreshToken"), device = Phone(install, "1.10.0") }, ct: Ct);
            Assert.True(updated.Status == HttpStatusCode.OK, updated.Body);
            var restoreCurrent = await SettingAsync("itg.mobile.current_version.android", "\"2.0.0\"");
            try
            {
                var policy = await h.GetAsync(C, "/api/kernel/mobile/policy", updated.Text("accessToken"), Ct);
                Assert.Equal(HttpStatusCode.OK, policy.Status);
                Assert.Equal("prompt", policy.Text("update"));
                Assert.Equal("1.10.0", policy.Text("minVersion"));
                Assert.Equal(72, policy.Json.GetProperty("backdatingHours").GetInt32()); // open point 2
                Assert.Equal(JsonValueKind.Null, policy.Json.GetProperty("maxOfflineHours").ValueKind); // open point 3: not set, offline features off
                Assert.Contains("mobile.apps", policy.Json.GetProperty("features").EnumerateArray().Select(e => e.GetString()));
                Assert.Equal("trusted", policy.Text("deviceTrust"));
            }
            finally
            {
                await restoreCurrent();
            }
        }
        finally
        {
            await restore();
        }
    }

    [Fact]
    public async Task FR_HRM_MOB_07_without_the_mobile_licence_no_phone_signs_in_and_the_device_endpoints_do_not_exist()
    {
        var (_, name) = await PersonAsync();
        var signIn = await MobileSignInAsync(name, NewInstall());
        var access = signIn.Text("accessToken")!;
        var before = await fx.SetClaimAsync(C, "addons", new JsonArray(), Ct);
        try
        {
            var refused = await MobileSignInAsync(name, NewInstall());
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
            Assert.Equal("errors.iam.device.not_licensed", refused.Text("title"));
            Assert.Equal("errors.iam.device.not_licensed", (await h.GetAsync(C, "/api/kernel/me", access, Ct)).Text("title"));
            Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync(C, "/api/iam/devices", h.AdminToken(C), Ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await h.SignInAsync(C, name, IdentityHarness.Password, Ct)).Status); // browsers are not affected
        }
        finally
        {
            await fx.RestoreClaimsAsync(C, before, CancellationToken.None);
        }
    }

    [Fact]
    public async Task FR_HRM_MSEC_05_MSEC_06_risk_signals_are_recorded_and_routed_by_the_settings_never_trusted_alone()
    {
        var (_, name) = await PersonAsync();
        var install = NewInstall();
        var flagged = await MobileSignInAsync(name, install, signals: new { rooted = true, unknown_signal = true });
        Assert.Equal(HttpStatusCode.OK, flagged.Status); // default: flag
        var device = DeviceOf(flagged.Text("accessToken")!);
        Assert.Equal("{\"rooted\": true}", await ScalarAsync<string>("select risk_signals::text from iam.devices where id = $1", device)); // unknown keys dropped
        Assert.NotNull(await ScalarAsync<object>("select risk_flagged_at from iam.devices where id = $1", device));
        Assert.Contains("iam.device.risk_flagged", await EventsOfAsync(device));
        var list = await h.GetAsync(C, "/api/iam/devices?flagged=true", h.AdminToken(C), Ct);
        Assert.Contains(list.Json.GetProperty("items").EnumerateArray(), d => d.GetProperty("id").GetGuid() == device);

        var restore = await SettingAsync("iam.device.mock_location_action", "\"block\"");
        try
        {
            var blocked = await MobileSignInAsync(name, install, signals: new { mock_location_seen = true });
            Assert.Equal(HttpStatusCode.Forbidden, blocked.Status);
            Assert.Equal("errors.iam.device.risk_blocked", blocked.Text("title"));
            var refresh = await h.PostAsync(C, "/api/iam/auth/refresh", new { refreshToken = flagged.Text("refreshToken"), device = Phone(install, signals: new { mock_location_seen = true }) }, ct: Ct);
            Assert.Equal("errors.iam.device.risk_blocked", refresh.Text("title"));
            Assert.Equal("trusted", await ScalarAsync<string>("select trust_state from iam.devices where id = $1", device)); // the signal alone changes no trust
            Assert.Equal(HttpStatusCode.OK, (await MobileSignInAsync(name, install)).Status); // without the signal the phone is let in again
        }
        finally
        {
            await restore();
        }
    }

    [Fact]
    public async Task FR_HRM_MOB_28_OFF_12_disabling_a_user_revokes_every_phone_with_the_wipe_and_the_reminder_job_tells_administrators_once()
    {
        var (user, name) = await PersonAsync();
        var phones = new List<Guid>();
        var tokens = new List<(string Refresh, string Install)>();
        foreach (var _ in Enumerable.Range(0, 2))
        {
            var install = NewInstall();
            var signIn = await MobileSignInAsync(name, install);
            phones.Add(DeviceOf(signIn.Text("accessToken")!));
            tokens.Add((signIn.Text("refreshToken")!, install));
        }

        IdentityTests.AssertDisabled(await h.PostAsync(C, $"/api/iam/users/{user}/status", new { status = "disabled", reason = "left" }, h.AdminToken(C), Ct));
        foreach (var phone in phones)
        {
            Assert.Equal("revoked", await ScalarAsync<string>("select trust_state from iam.devices where id = $1", phone));
            Assert.NotNull(await ScalarAsync<object>("select wipe_requested_at from iam.devices where id = $1", phone));
        }

        // The phones' sessions were ended by the revoke, not by the status change, so each phone learns of the wipe at its next refresh (review S1.61a M3).
        Assert.Equal("errors.iam.device.wipe_required", (await PhoneRefreshAsync(tokens[0].Refresh, tokens[0].Install)).Text("title"));
        Assert.Equal(2L, await h.CountAsync(C, "select count(*) from iam.sessions where device_id = any($1) and revoked_reason = 'device_revoked'", Ct, phones.ToArray()));

        // Nothing is due before the reminder days; afterwards one reminder per phone, never twice.
        var admin = await AdminAsync(grantDevices: true);
        // Phones other tests of this customer revoked and never confirmed are not counted here, whatever ran before.
        await ExecAsync("update iam.devices set wipe_reminded_at = now() where wipe_requested_at is not null and wipe_confirmed_at is null and wipe_reminded_at is null and id <> all($1)", phones.ToArray());
        Assert.Contains(await RunReminderJobAsync(), l => l.Contains("0 unconfirmed wipe reminder", StringComparison.Ordinal));
        h.Clock.Advance(TimeSpan.FromDays(4));
        var log = await RunReminderJobAsync();
        Assert.Contains(log, l => l.Contains("2 unconfirmed wipe reminder", StringComparison.Ordinal));
        Assert.Equal(2L, await h.CountAsync(C, "select count(*) from iam.outbox_messages where event_type = 'iam.device.wipe_unconfirmed' and aggregate_id = any($1) and payload -> 'recipients' @> to_jsonb(array[$2::text])", Ct, phones.ToArray(), admin.ToString()));
        Assert.Contains(await RunReminderJobAsync(), l => l.Contains("0 unconfirmed wipe reminder", StringComparison.Ordinal));
        _ = name;
    }

    // ------------------------------------------------------------------ support

    private async Task<string> InstallOfAsync(Guid device)
    {
        // The installation identifier is never stored; tests remember the ones they sent. Find it among the sign-ins of this test by its hash.
        var hash = await ScalarAsync<string>("select install_id_hash from iam.devices where id = $1", device);
        return Installs.TryGetValue(hash, out var install) ? install : throw new InvalidOperationException("unknown installation");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Installs = new(StringComparer.Ordinal);

    private async Task<List<string>> EventsOfAsync(Guid device)
    {
        await using var c = await h.OwnerAsync(C, Ct);
        await using var command = new Npgsql.NpgsqlCommand("select event_type from iam.outbox_messages where aggregate_id = $1 order by occurred_at, id", c);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = device });
        var list = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }

    /// <summary>An active administrator user (the allow-all checker grants it every permission); with <paramref name="grantDevices"/> it also holds a role with <c>iam.devices.manage</c>.</summary>
    private async Task<Guid> AdminAsync(bool grantDevices = false)
    {
        var id = Guid.CreateVersion7();
        var name = "adm" + Guid.NewGuid().ToString("N")[..10];
        await ExecAsync("""
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@example.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, id, name, BaselineSeed.SystemUserId);
        if (grantDevices)
        {
            await ExecAsync("""
                insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                select $1, $2, r.id, null, 'test', current_date - 1, now(), $3, now(), $3 from iam.roles r where r.code = 'tenant_admin'
                """, Guid.CreateVersion7(), id, BaselineSeed.SystemUserId);
        }

        return id;
    }

    private async Task<List<string>> RunReminderJobAsync()
    {
        ResolvedTenant tenant;
        await using (var cp = new Npgsql.NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await TenantDirectory.FindByCodeAsync(cp, C, Ct))!;
        }

        var dataSource = await h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        var log = new List<string>();
        await new DeviceWipeReminderJob().RunAsync(new FakeRun(scope.ServiceProvider, log), Ct);
        return log;
    }

    private sealed class FakeRun(IServiceProvider services, List<string> log) : Erp.Kernel.Contracts.Jobs.IJobExecution
    {
        public Guid RunId { get; } = Guid.CreateVersion7();

        public string Code => Erp.Kernel.Contracts.Identity.MobileCodes.WipeReminderJob;

        public Guid? CompanyId => null;

        public JsonElement Parameters => JsonDocument.Parse("{}").RootElement;

        public JsonElement? Checkpoint => null;

        public int Attempt => 1;

        public DateTimeOffset? ScheduledFor => null;

        public IServiceProvider Services { get; } = services;

        public Task CommitChunkAsync(Func<System.Data.Common.DbConnection, System.Data.Common.DbTransaction, CancellationToken, Task>? work, object? checkpoint, decimal? progressPct, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task LogAsync(string level, string message, CancellationToken cancellationToken)
        {
            log.Add(level + ": " + message);
            return Task.CompletedTask;
        }
    }
}
