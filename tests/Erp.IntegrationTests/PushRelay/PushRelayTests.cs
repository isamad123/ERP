using System.Net;
using System.Security.Cryptography;
using System.Text;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.PushRelay;

namespace Erp.IntegrationTests.PushRelay;

/// <summary>
/// The vendor's push relay (slice S1.77a Build items 1 to 6; FR-KRN-NTF-09, FR-HRM-NTF-06; R-770, R-771, R-777 to R-781): an on-premises installation registers
/// its key with its signed licence and sends exactly the R-717 fields; replay, tampering, a stale time, an unknown or revoked key, a licence that is not
/// on-premises, has no add-on, has ended, is older or blocked, extra content and the limits are refused; a rotation is endorsed by the current key and the old
/// key works through the overlap only; a blocked licence is unblocked only by a second platform admin; the relay keeps no token or message text and logs none;
/// it runs on its own login; the purge removes what it may. Every host in these tests serves customers too: the relay answers only on the console host.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PushRelayTests(TenancyFixture fx) : IAsyncLifetime
{
    private RelayRig rig = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => rig = await RelayRig.StartAsync(fx, Ct);

    public async ValueTask DisposeAsync() => await rig.DisposeAsync();

    private static string? Title(Answer a) => a.Text("title");

    private async Task<Installation> RegisteredAsync(string? code = null, CancellationToken ct = default)
    {
        var inst = rig.NewInstallation(code ?? RelayRig.NewCode());
        await rig.OpenWindowAsync(inst.Code, ct);
        var registered = await inst.RegisterAsync(rig.Licence(inst.Code), ct: ct);
        Assert.True(registered.Status == HttpStatusCode.Created, registered.Body);
        return inst;
    }

    [Fact]
    public async Task FR_KRN_NTF_09_an_installation_registers_with_its_signed_licence_and_the_relay_sends_only_the_allowed_fields_once_per_id()
    {
        using var inst = rig.NewInstallation(RelayRig.NewCode());
        var closed = await inst.RegisterAsync(rig.Licence(inst.Code, endsOn: new DateOnly(2099, 12, 31)), ct: Ct);
        Assert.Equal(PushRelayErrors.RegistrationClosed, closed.Text("title")); // a licence file alone never registers a first key (review H1)
        await rig.OpenWindowAsync(inst.Code, Ct);
        var registered = await inst.RegisterAsync(rig.Licence(inst.Code, endsOn: new DateOnly(2099, 12, 31)), ct: Ct);
        Assert.True(registered.Status == HttpStatusCode.Created, registered.Body);
        Assert.Equal(inst.Code, registered.Text("licenceCode"));
        Assert.Equal("2099-12-31", registered.Text("licenceEndsOn"));

        var id = Guid.CreateVersion7();
        var sent = await inst.SendAsync(id, token: "secret-device-token-AAA", ct: Ct);
        Assert.True(sent.Status == HttpStatusCode.OK, sent.Body);
        Assert.Equal("delivered", sent.Text("outcome"));
        Assert.False(sent.Json.GetProperty("duplicate").GetBoolean());
        var handed = Assert.Single(rig.Provider.Sent);
        Assert.Equal(new PushMessage("secret-device-token-AAA", "notifications.push.hrm.leave_request.approved", "/leave/requests/1", "ur"), handed);

        // The same notification id again is answered from its record: nothing is sent twice and no limit is used.
        var again = await inst.SendAsync(id, token: "secret-device-token-AAA", ct: Ct);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.True(again.Json.GetProperty("duplicate").GetBoolean());
        Assert.Single(rig.Provider.Sent);

        await using var cp = await rig.OpenAsync(Ct);
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, """
            select count(*) from cp.push_relay_deliveries d join cp.push_relay_licences l on l.id = d.push_relay_licence_id
            where l.licence_code = $1 and d.notification_id = $2 and d.outcome_code = 'delivered' and d.attempts = 1
            """, Ct, inst.Code, id));
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, """
            select count(*) from cp.push_relay_usage u join cp.push_relay_licences l on l.id = u.push_relay_licence_id
            where l.licence_code = $1 and u.window_kind = 'day' and u.sent = 1 and u.refused = 0
            """, Ct, inst.Code));
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'push_relay.key_registered' and details ->> 'licence' = $1 and platform_user_id is null", Ct, inst.Code));
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'push_relay.registration_refused' and details ->> 'licence' = $1 and outcome = 'refused'", Ct, inst.Code));
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_windows where licence_code = $1 and used_key_id = $2", Ct, inst.Code, inst.KeyId));

        // No relay table holds the token, the title key, the link or the language (R-770 ruling 2, R-717): a scan of every text and byte column.
        foreach (var table in new[] { "push_relay_licences", "push_relay_installations", "push_relay_nonces", "push_relay_usage", "push_relay_deliveries" })
        {
            Assert.Equal(0, await TenancyFixture.CountAsync(cp, $"select count(*) from cp.{table} t where t::text like '%secret-device-token%' or t::text like '%leave_request%' or t::text like '%/leave/requests%'", Ct));
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_replay_tampering_a_stale_time_missing_headers_and_unknown_keys_are_refused()
    {
        using var inst = await RegisteredAsync(ct: Ct);
        var body = RelayRig.Json(Installation.Message(Guid.CreateVersion7()));
        var nonce = RelayRig.NewNonce();
        Assert.Equal(HttpStatusCode.OK, (await rig.PostAsync(PushRelayProtocol.SendPath, body, inst.KeyId, inst.Key, nonce: nonce, ct: Ct)).Status);

        var replay = await rig.PostAsync(PushRelayProtocol.SendPath, body, inst.KeyId, inst.Key, nonce: nonce, ct: Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.Status);
        Assert.Equal(PushRelayErrors.Replayed, Title(replay));

        var tampered = RelayRig.Json(Installation.Message(Guid.CreateVersion7(), token: "attacker-token"));
        var changed = await rig.PostAsync(PushRelayProtocol.SendPath, tampered, inst.KeyId, inst.Key, signedBody: body, ct: Ct);
        Assert.Equal(PushRelayErrors.SignatureInvalid, Title(changed));
        var otherPath = await rig.PostAsync(PushRelayProtocol.SendPath, body, inst.KeyId, inst.Key, signedPath: PushRelayProtocol.RegisterPath, ct: Ct);
        Assert.Equal(PushRelayErrors.SignatureInvalid, Title(otherPath));
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(PushRelayErrors.SignatureInvalid, Title(await rig.PostAsync(PushRelayProtocol.SendPath, body, inst.KeyId, stranger, ct: Ct))); // another's key cannot use this id

        var stale = await rig.PostAsync(PushRelayProtocol.SendPath, body, inst.KeyId, inst.Key, time: rig.Clock.UtcNow.AddSeconds(-(RelayRig.WindowSeconds + 1)).ToUnixTimeSeconds(), ct: Ct);
        Assert.Equal(PushRelayErrors.TimeOutsideWindow, Title(stale));
        var future = await rig.PostAsync(PushRelayProtocol.SendPath, body, inst.KeyId, inst.Key, time: rig.Clock.UtcNow.AddSeconds(RelayRig.WindowSeconds + 1).ToUnixTimeSeconds(), ct: Ct);
        Assert.Equal(PushRelayErrors.TimeOutsideWindow, Title(future));

        var unknown = await rig.PostAsync(PushRelayProtocol.SendPath, body, "unknown-key-0001", stranger, ct: Ct);
        Assert.Equal(PushRelayErrors.SignatureInvalid, Title(unknown)); // review L9: an unknown key id is not told apart from a wrong signature
        var twice = await rig.PostAsync(PushRelayProtocol.SendPath, body, inst.KeyId, inst.Key, headers: h => h.Add(PushRelayProtocol.NonceHeader, RelayRig.NewNonce()), ct: Ct);
        Assert.Equal(PushRelayErrors.SignatureMissing, Title(twice)); // a header given twice counts as missing
        using (var client = TenancyFixture.Client(rig.H.App, TenancyFixture.ConsoleHost))
        {
            using var bare = await client.PostAsync(new Uri(PushRelayProtocol.SendPath, UriKind.Relative), new ByteArrayContent(body), Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, bare.StatusCode);
            Assert.Contains(PushRelayErrors.SignatureMissing, await bare.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Single(rig.Provider.Sent); // only the first, valid request reached the provider
    }

    [Fact]
    public async Task FR_KRN_NTF_09_the_relay_answers_only_on_the_platform_host_and_a_host_without_the_relay_refuses()
    {
        using var inst = await RegisteredAsync(ct: Ct);
        var body = RelayRig.Json(Installation.Message(Guid.CreateVersion7()));
        foreach (var host in new[] { TenancyFixture.HostOf(fx.CodeA), TenancyFixture.HostOf(fx.CodeB) })
        {
            var onCustomer = await rig.PostAsync(PushRelayProtocol.SendPath, body, inst.KeyId, inst.Key, host: host, ct: Ct);
            Assert.Equal(HttpStatusCode.NotFound, onCustomer.Status);
            Assert.Equal(string.Empty, onCustomer.Body); // exactly a path that does not exist
        }

        // Review L1: on the console host of an enabled relay, a customer's token and a body naming customer A meet the relay's own refusal and change nothing.
        await using (var cp = await rig.OpenAsync(Ct))
        {
            var before = await TenancyFixture.CountAsync(cp, "select (select count(*) from cp.push_relay_licences) + (select count(*) from cp.push_relay_installations) + (select count(*) from cp.push_relay_deliveries)", Ct);
            foreach (var path in new[] { PushRelayProtocol.SendPath, PushRelayProtocol.RegisterPath })
            {
                using var withToken = TenancyFixture.Client(rig.H.App, TenancyFixture.ConsoleHost, fx.Token(fx.CodeA));
                using var answer = await withToken.PostAsync(new Uri(path, UriKind.Relative),
                    new StringContent($$"""{"licence":"{{fx.CodeA}}","tenant":"{{fx.CodeA}}","keyId":"probe-key-0001"}""", Encoding.UTF8, "application/json"), Ct);
                Assert.Equal(HttpStatusCode.Unauthorized, answer.StatusCode);
                Assert.Contains(PushRelayErrors.SignatureMissing, await answer.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            }

            Assert.Equal(before, await TenancyFixture.CountAsync(cp, "select (select count(*) from cp.push_relay_licences) + (select count(*) from cp.push_relay_installations) + (select count(*) from cp.push_relay_deliveries)", Ct));
        }

        Assert.Empty(rig.Provider.Sent);
        using var client = TenancyFixture.Client(fx.App, TenancyFixture.ConsoleHost); // the fixture's host: the relay is not switched on there
        using var off = await client.PostAsync(new Uri(PushRelayProtocol.SendPath, UriKind.Relative), new ByteArrayContent(body), Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, off.StatusCode);
        Assert.Contains(PushRelayErrors.NotConfigured, await off.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_KRN_NTF_09_only_a_valid_on_premises_licence_with_the_add_on_registers_and_a_newer_licence_changes_what_may_be_sent()
    {
        var code = RelayRig.NewCode();
        using var inst = rig.NewInstallation(code);
        Assert.Equal(PushRelayErrors.NotOnPremises, Title(await inst.RegisterAsync(rig.Licence(code, deployment: "saas"), ct: Ct)));
        Assert.Equal(PushRelayErrors.NotOnPremises, Title(await rig.NewInstallation(fx.CodeA).RegisterAsync(rig.Licence(fx.CodeA), ct: Ct))); // a SaaS customer of this platform
        using var forger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(PushRelayErrors.LicenceInvalid, Title(await inst.RegisterAsync(rig.Licence(code, signer: forger), ct: Ct))); // not signed by the vendor
        var tampered = rig.Licence(code).Replace("\"version\": 1", "\"version\": 7", StringComparison.Ordinal);
        Assert.Equal(PushRelayErrors.LicenceInvalid, Title(await inst.RegisterAsync(tampered, ct: Ct)));
        Assert.Equal(PushRelayErrors.LicenceInvalid, Title(await inst.RegisterAsync(rig.Licence(code, from: DateOnly.FromDateTime(rig.Clock.UtcNow.UtcDateTime).AddDays(3)), ct: Ct)));
        Assert.Equal(PushRelayErrors.NotLicensed, Title(await inst.RegisterAsync(rig.Licence(code, mobileApps: false), ct: Ct)));
        Assert.Equal(PushRelayErrors.LicenceExpired, Title(await inst.RegisterAsync(rig.Licence(code, endsOn: DateOnly.FromDateTime(rig.Clock.UtcNow.UtcDateTime).AddDays(-1)), ct: Ct)));
        await using (var cp = await rig.OpenAsync(Ct))
        {
            Assert.Equal(0, await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_licences where licence_code = $1", Ct, code)); // refused licences leave nothing
        }

        // A licence that ends tomorrow sends today and is refused once it has ended.
        var today = DateOnly.FromDateTime(rig.Clock.UtcNow.UtcDateTime);
        await rig.OpenWindowAsync(code, Ct);
        Assert.Equal(HttpStatusCode.Created, (await inst.RegisterAsync(rig.Licence(code, version: 2, endsOn: today.AddDays(1)), ct: Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await inst.SendAsync(ct: Ct)).Status);
        Assert.Equal(PushRelayErrors.LicenceOlder, Title(await inst.RegisterAsync(rig.Licence(code, version: 1), ct: Ct)));
        rig.Clock.Advance(TimeSpan.FromDays(2));
        var ended = await inst.SendAsync(ct: Ct);
        Assert.Equal(HttpStatusCode.Forbidden, ended.Status);
        Assert.Equal(PushRelayErrors.LicenceExpired, Title(ended));

        // The licence refresh presents a newer licence: renewed without the add-on, the relay records it and refuses to send.
        var renewed = await inst.RegisterAsync(rig.Licence(code, version: 3, mobileApps: false, endsOn: today.AddYears(1)), ct: Ct);
        Assert.Equal(HttpStatusCode.Forbidden, renewed.Status);
        Assert.Equal(PushRelayErrors.NotLicensed, Title(renewed));
        Assert.Equal(PushRelayErrors.NotLicensed, Title(await inst.SendAsync(ct: Ct)));
        Assert.Equal(HttpStatusCode.OK, (await inst.RegisterAsync(rig.Licence(code, version: 4, endsOn: today.AddYears(1)), ct: Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await inst.SendAsync(ct: Ct)).Status);
        await using (var cp = await rig.OpenAsync(Ct))
        {
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_licences where licence_code = $1 and licence_version = 4 and mobile_apps and last_refusal_code = 'not_licensed'", Ct, code));
        }
    }

    [Fact]
    public async Task FR_HRM_NTF_06_a_message_with_any_further_field_or_a_bad_value_is_refused_and_counted()
    {
        using var inst = await RegisteredAsync(ct: Ct);
        var extra = new { notificationId = Guid.CreateVersion7().ToString("D"), token = "t-1", titleKey = "notifications.push.x", link = "/x", language = "en", body = "Salary 125000 for Ayesha" };
        var refused = await rig.PostAsync(PushRelayProtocol.SendPath, RelayRig.Json(extra), inst.KeyId, inst.Key, ct: Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal(PushRelayErrors.ContentRefused, Title(refused));
        Assert.Equal("unknown_field", refused.Json.GetProperty("problems")[0].GetString());
        Assert.DoesNotContain("Ayesha", refused.Body, StringComparison.Ordinal);

        var external = await inst.SendAsync(link: "https://phish.example/x", ct: Ct);
        Assert.Equal("link", external.Json.GetProperty("problems")[0].GetString());
        Assert.Empty(rig.Provider.Sent);
        await using var cp = await rig.OpenAsync(Ct);
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, """
            select count(*) from cp.push_relay_usage u join cp.push_relay_licences l on l.id = u.push_relay_licence_id
            where l.licence_code = $1 and u.window_kind = 'day' and u.sent = 0 and u.refused = 2 and l.last_refusal_code = 'content_refused'
            """, Ct, inst.Code));
    }

    [Fact]
    public async Task FR_KRN_NTF_09_limits_per_minute_and_per_day_are_counted_per_licence_and_raised_only_by_the_console()
    {
        using var inst = await RegisteredAsync(ct: Ct);
        using var other = await RegisteredAsync(ct: Ct);
        for (var i = 0; i < RelayRig.PerMinute; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await inst.SendAsync(ct: Ct)).Status);
        }

        var minute = await inst.SendAsync(ct: Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, minute.Status);
        Assert.Equal(PushRelayErrors.RateLimited, Title(minute));
        Assert.Equal(HttpStatusCode.OK, (await other.SendAsync(ct: Ct)).Status); // another licence has its own count

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.OK, (await inst.SendAsync(ct: Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await inst.SendAsync(ct: Ct)).Status); // five today
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(PushRelayErrors.RateLimited, Title(await inst.SendAsync(ct: Ct))); // the day's limit

        // Raised on request (R-771) by a licensing person; a support person may read but not change.
        var licensing = await rig.H.PersonAsync(PlatformRoles.Licensing, Ct);
        var support = await rig.H.PersonAsync(PlatformRoles.Support, Ct);
        var list = await rig.H.GetConsoleAsync("/api/platform/push-relay", support.AccessToken, Ct);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        var row = list.Json.GetProperty("licences").EnumerateArray().Single(l => l.GetProperty("licenceCode").GetString() == inst.Code);
        Assert.Equal(RelayRig.PerDay, row.GetProperty("sentToday").GetInt32());
        Assert.Equal(RelayRig.PerDay, row.GetProperty("limitPerDay").GetInt32());
        var id = row.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await rig.H.PostConsoleAsync($"/api/platform/push-relay/licences/{id}/limits", new { ratePerMinute = 50, ratePerDay = 100, reason = "x" }, support.AccessToken, Ct)).Status);
        var invalid = await rig.H.PostConsoleAsync($"/api/platform/push-relay/licences/{id}/limits", new { ratePerMinute = 500, ratePerDay = 100, reason = "customer asked" }, licensing.AccessToken, Ct);
        Assert.Equal(PushRelayConsoleErrors.LimitInvalid, Title(invalid));
        var raised = await rig.H.PostConsoleAsync($"/api/platform/push-relay/licences/{id}/limits", new { ratePerMinute = 50, ratePerDay = 100, reason = "customer asked" }, licensing.AccessToken, Ct);
        Assert.True(raised.Status == HttpStatusCode.OK, raised.Body);
        Assert.Equal(100, raised.Json.GetProperty("detail").GetProperty("licence").GetProperty("limitPerDay").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await inst.SendAsync(ct: Ct)).Status);
        await using var cp = await rig.OpenAsync(Ct);
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'platform.push_relay.limits' and platform_user_id = $1 and outcome = 'success'", Ct, licensing.Id));
    }

    [Fact]
    public async Task FR_KRN_NTF_09_without_limits_the_relay_refuses_and_says_so()
    {
        await using var bare = await RelayRig.StartAsync(fx, Ct, new Dictionary<string, string?> { ["PushRelay:RatePerDay"] = null });
        using var inst = bare.NewInstallation(RelayRig.NewCode());
        await bare.OpenWindowAsync(inst.Code, Ct);
        Assert.Equal(HttpStatusCode.Created, (await inst.RegisterAsync(bare.Licence(inst.Code), ct: Ct)).Status);
        var refused = await inst.SendAsync(ct: Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.Status);
        Assert.Equal(PushRelayErrors.LimitsNotSet, Title(refused));
        Assert.Empty(bare.Provider.Sent);
    }

    [Fact]
    public async Task FR_KRN_NTF_09_one_person_blocks_a_licence_at_once_and_only_a_second_platform_admin_unblocks_it()
    {
        using var inst = await RegisteredAsync(ct: Ct);
        var licensing = await rig.H.PersonAsync(PlatformRoles.Licensing, Ct);
        var admin = await rig.H.PersonAsync(PlatformRoles.PlatformAdmin, Ct);
        var id = await LicenceIdAsync(inst.Code);

        Assert.Equal(Erp.Kernel.Application.ControlPlane.PlatformConsole.PlatformErrors.ReasonRequired, Title(await rig.H.PostConsoleAsync($"/api/platform/push-relay/licences/{id}/block", new { reason = " " }, licensing.AccessToken, Ct)));
        var blocked = await rig.H.PostConsoleAsync($"/api/platform/push-relay/licences/{id}/block", new { reason = "abuse reported" }, licensing.AccessToken, Ct);
        Assert.True(blocked.Status == HttpStatusCode.OK, blocked.Body);
        var refused = await inst.SendAsync(ct: Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal(PushRelayErrors.LicenceBlocked, Title(refused));
        Assert.Equal(PushRelayErrors.LicenceBlocked, Title(await inst.RegisterAsync(rig.Licence(inst.Code), ct: Ct))); // nor can it register while blocked

        var asked = await rig.H.PostConsoleAsync($"/api/platform/push-relay/licences/{id}/unblock-request", new { reason = "resolved with the customer" }, licensing.AccessToken, Ct);
        Assert.True(asked.Status == HttpStatusCode.Created, asked.Body);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(PlatformRequestErrors.AlreadyOpen, Title(await rig.H.PostConsoleAsync($"/api/platform/push-relay/licences/{id}/unblock-request", new { reason = "again" }, admin.AccessToken, Ct)));
        var own = await rig.H.PostConsoleAsync($"/api/platform/requests/{request}/approve", new { note = "x" }, licensing.AccessToken, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, own.Status); // the asker never decides their own request
        Assert.Equal(PlatformRequestErrors.OwnRequest, Title(own));
        Assert.Equal(PushRelayErrors.LicenceBlocked, Title(await inst.SendAsync(ct: Ct)));

        var approved = await rig.H.PostConsoleAsync($"/api/platform/requests/{request}/approve", new { note = "checked" }, admin.AccessToken, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("applied", approved.Text("status"));
        Assert.Equal(HttpStatusCode.OK, (await inst.SendAsync(ct: Ct)).Status);
        await using var cp = await rig.OpenAsync(Ct);
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'platform.push_relay.block' and platform_user_id = $1 and outcome = 'success'", Ct, licensing.Id));
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'platform.push_relay.unblock' and platform_user_id = $1 and details ->> 'request' = $2::text", Ct, admin.Id, request));
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_licences where id = $1 and status = 'active' and blocked_at is null", Ct, id));
    }

    [Fact]
    public async Task FR_KRN_NTF_09_a_rotation_needs_the_current_keys_endorsement_and_the_old_key_works_only_through_the_overlap()
    {
        using var first = await RegisteredAsync(ct: Ct);
        using var next = rig.NewInstallation(first.Code);
        var licence = rig.Licence(first.Code);

        // A copy of the licence file alone never adds a key while one is in use.
        Assert.Equal(PushRelayErrors.EndorsementRequired, Title(await next.RegisterAsync(licence, ct: Ct)));
        using var wrong = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(PushRelayErrors.EndorsementInvalid, Title(await next.RegisterAsync(licence, replaces: first, endorser: wrong, ct: Ct)));
        var rotated = await next.RegisterAsync(licence, replaces: first, ct: Ct);
        Assert.True(rotated.Status == HttpStatusCode.Created, rotated.Body);
        Assert.Equal(first.KeyId, rotated.Text("replacedKeyId"));
        Assert.Equal(HttpStatusCode.OK, (await next.RegisterAsync(licence, ct: Ct)).Status); // the licence refresh of the registered key

        Assert.Equal(HttpStatusCode.OK, (await first.SendAsync(ct: Ct)).Status); // in the overlap
        Assert.Equal(HttpStatusCode.OK, (await next.SendAsync(ct: Ct)).Status);
        rig.Clock.Advance(PushRelayRules.KeyOverlap);
        Assert.Equal(PushRelayErrors.KeyRevoked, Title(await first.SendAsync(ct: Ct)));
        Assert.Equal(HttpStatusCode.OK, (await next.SendAsync(ct: Ct)).Status);

        // A key id is one installation's: another licence cannot take it, and the same id with another key is refused.
        using var squatter = new Installation(rig, RelayRig.NewCode(), next.KeyId);
        await rig.OpenWindowAsync(squatter.Code, Ct);
        Assert.Equal(PushRelayErrors.KeyTaken, Title(await squatter.RegisterAsync(rig.Licence(squatter.Code), ct: Ct)));

        // The console revokes the key in use; the installation then registers a new one with its licence alone (the recovery path).
        var admin = await rig.H.PersonAsync(PlatformRoles.PlatformAdmin, Ct);
        var detail = await rig.H.GetConsoleAsync($"/api/platform/push-relay/licences/{await LicenceIdAsync(first.Code)}", admin.AccessToken, Ct);
        var keys = detail.Json.GetProperty("installations").EnumerateArray().ToDictionary(k => k.GetProperty("keyId").GetString()!, k => k);
        Assert.Equal("retired", keys[first.KeyId].GetProperty("state").GetString());
        Assert.Equal("active", keys[next.KeyId].GetProperty("state").GetString());
        Assert.Equal(first.KeyId, keys[next.KeyId].GetProperty("replacesKeyId").GetString());
        var revoke = await rig.H.PostConsoleAsync($"/api/platform/push-relay/keys/{keys[next.KeyId].GetProperty("id").GetGuid()}/revoke", new { reason = "server stolen" }, admin.AccessToken, Ct);
        Assert.True(revoke.Status == HttpStatusCode.OK, revoke.Body);
        Assert.Equal(PushRelayErrors.KeyRevoked, Title(await next.SendAsync(ct: Ct)));
        // Review H1: after the revoke a copy of the licence file alone registers nothing; a platform person opens a window on the console, which admits one key.
        using var thief = rig.NewInstallation(first.Code);
        Assert.Equal(PushRelayErrors.RegistrationClosed, Title(await thief.RegisterAsync(licence, ct: Ct)));
        var support = await rig.H.PersonAsync(PlatformRoles.Support, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await rig.H.PostConsoleAsync("/api/platform/push-relay/windows", new { licenceCode = first.Code, hours = 4, reason = "x" }, support.AccessToken, Ct)).Status);
        Assert.Equal(Erp.Kernel.Application.ControlPlane.PushRelay.PushRelayConsoleErrors.WindowInvalid,
            Title(await rig.H.PostConsoleAsync("/api/platform/push-relay/windows", new { licenceCode = first.Code, hours = 100, reason = "new server" }, admin.AccessToken, Ct)));
        var opened = await rig.H.PostConsoleAsync("/api/platform/push-relay/windows", new { licenceCode = first.Code, hours = 4, reason = "new server after theft" }, admin.AccessToken, Ct);
        Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
        Assert.Equal("open", opened.Json.GetProperty("window").GetProperty("state").GetString());
        Assert.Equal(PlatformRequestErrors.AlreadyOpen, Title(await rig.H.PostConsoleAsync("/api/platform/push-relay/windows", new { licenceCode = first.Code, hours = 4, reason = "again" }, admin.AccessToken, Ct)));
        using var recovered = rig.NewInstallation(first.Code);
        Assert.Equal(HttpStatusCode.Created, (await recovered.RegisterAsync(licence, ct: Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await recovered.SendAsync(ct: Ct)).Status);
        Assert.Equal(PushRelayErrors.EndorsementRequired, Title(await thief.RegisterAsync(licence, ct: Ct))); // the window admitted one key and closed
        var windowId = opened.Json.GetProperty("window").GetProperty("id").GetGuid();
        Assert.Equal(Erp.Kernel.Application.ControlPlane.PushRelay.PushRelayConsoleErrors.WindowNotOpen,
            Title(await rig.H.PostConsoleAsync($"/api/platform/push-relay/windows/{windowId}/close", new { reason = "done" }, admin.AccessToken, Ct)));
        var page = await rig.H.GetConsoleAsync($"/api/platform/push-relay/licences/{await LicenceIdAsync(first.Code)}", admin.AccessToken, Ct);
        Assert.Contains(page.Json.GetProperty("windows").EnumerateArray(), w => w.GetProperty("state").GetString() == "used" && w.GetProperty("usedKeyId").GetString() == recovered.KeyId);
    }

    [Fact]
    public async Task FR_KRN_NTF_09_a_provider_failure_asks_the_installation_to_try_again_and_the_same_id_is_sent_once_it_works()
    {
        using var inst = await RegisteredAsync(ct: Ct);
        var id = Guid.CreateVersion7();
        rig.Provider.Outcome = PushDelivery.Retry;
        var failed = await inst.SendAsync(id, ct: Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
        Assert.Equal(PushRelayErrors.ProviderUnavailable, Title(failed));
        rig.Provider.Outcome = PushDelivery.Unregistered;
        var gone = await inst.SendAsync(id, ct: Ct);
        Assert.Equal("unregistered", gone.Text("outcome"));
        Assert.Equal(2, rig.Provider.Sent.Count);
        await using var cp = await rig.OpenAsync(Ct);
        Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_deliveries where notification_id = $1 and attempts = 2 and outcome_code = 'unregistered'", Ct, id));
    }

    [Fact]
    public async Task FR_KRN_NTF_09_nothing_of_a_message_or_licence_is_logged()
    {
        using var inst = rig.NewInstallation(RelayRig.NewCode());
        var licence = rig.Licence(inst.Code);
        await rig.OpenWindowAsync(inst.Code, Ct);
        await inst.RegisterAsync(licence, ct: Ct);
        await inst.SendAsync(token: "log-probe-token-XYZ", link: "/log/probe/path", ct: Ct);
        await rig.PostAsync(PushRelayProtocol.SendPath, Encoding.UTF8.GetBytes("""{"token":"log-probe-token-XYZ","extra":"log-probe-extra"}"""), inst.KeyId, inst.Key, ct: Ct);
        rig.Provider.Outcome = PushDelivery.Retry;
        await inst.SendAsync(token: "log-probe-token-XYZ", ct: Ct);
        var signature = System.Text.Json.Nodes.JsonNode.Parse(licence)!["signature"]!.GetValue<string>();
        foreach (var line in rig.Logs.Lines)
        {
            Assert.DoesNotContain("log-probe", line, StringComparison.Ordinal);
            Assert.DoesNotContain("leave_request", line, StringComparison.Ordinal);
            Assert.DoesNotContain(signature, line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_the_relay_login_reaches_its_own_tables_only()
    {
        await using var relay = new Npgsql.NpgsqlConnection(rig.RelayConnection);
        await relay.OpenAsync(Ct);
        foreach (var (table, privilege, expected) in new (string, string, bool)[]
        {
            ("cp.push_relay_deliveries", "delete", true),
            ("cp.push_relay_nonces", "insert", true),
            ("cp.platform_audit", "insert", true),
            ("cp.platform_audit", "update", false),
            ("cp.platform_audit", "select", false),
            ("cp.entitlements", "select", false),
            ("cp.tenant_databases", "select", false),
            ("cp.platform_users", "select", false),
            ("cp.push_relay_licences", "delete", false),
            ("cp.push_relay_installations", "delete", false),
        })
        {
            Assert.True(expected == (await TenancyFixture.CountAsync(relay, $"select case when has_table_privilege(current_user, '{table}', '{privilege}') then 1 else 0 end", Ct) == 1),
                $"{privilege} on {table} should be {expected}");
        }

        // Only the columns the relay sets: it can never block, unblock, revoke or raise limits itself.
        Assert.Equal(0, await TenancyFixture.CountAsync(relay, "select case when has_column_privilege(current_user, 'cp.push_relay_licences', 'status', 'update') then 1 else 0 end", Ct));
        Assert.Equal(0, await TenancyFixture.CountAsync(relay, "select case when has_column_privilege(current_user, 'cp.push_relay_installations', 'revoked_at', 'update') then 1 else 0 end", Ct));
        Assert.Equal(0, await TenancyFixture.CountAsync(relay, "select case when has_column_privilege(current_user, 'cp.tenants', 'name', 'select') then 1 else 0 end", Ct));
    }

    [Fact]
    public async Task FR_KRN_NTF_09_the_purge_removes_old_nonces_counts_and_records_and_keeps_records_without_a_retention()
    {
        using var inst = await RegisteredAsync(ct: Ct);
        var old = Guid.CreateVersion7();
        Assert.Equal(HttpStatusCode.OK, (await inst.SendAsync(old, ct: Ct)).Status);
        var installation = await ScalarGuidAsync("select id from cp.push_relay_installations where key_id = $1", inst.KeyId);
        var licence = await LicenceIdAsync(inst.Code);
        var now = rig.Clock.UtcNow;

        var keep = new PushRelayOptions(true, rig.RelayConnection, null, null, NonceWindowSeconds: 300, DeliveryRetentionDays: null, PurgeMinutes: 10);
        var later = now.AddDays(40);
        var purged = await PushRelayPurge.RunAsync(keep, later, Ct);
        Assert.True(purged.Nonces >= 2); // the registration's and the send's nonce of this installation at least
        Assert.Equal(0, purged.Deliveries); // no retention set: nothing is purged that nobody chose to purge
        await using (var cp = await rig.OpenAsync(Ct))
        {
            Assert.Equal(0, await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_nonces where push_relay_installation_id = $1", Ct, installation));
            Assert.Equal(0, await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_usage where push_relay_licence_id = $1 and window_kind = 'minute'", Ct, licence));
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_deliveries where notification_id = $1", Ct, old));
        }

        var retention = keep with { DeliveryRetentionDays = 30 };
        Assert.True((await PushRelayPurge.RunAsync(retention, later, Ct)).Deliveries >= 1);
        await using (var cp = await rig.OpenAsync(Ct))
        {
            Assert.Equal(0, await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_deliveries where notification_id = $1", Ct, old));
            Assert.Equal(0, await TenancyFixture.CountAsync(cp, "select count(*) from cp.push_relay_usage where push_relay_licence_id = $1", Ct, licence));
        }
    }

    [Fact]
    public async Task FR_KRN_NTF_09_the_relay_follows_the_vendors_record_a_revoked_signing_key_and_stops_without_a_licence_refresh()
    {
        var ct = Ct;
        // A licence signed with a vendor key of its own, so revoking that key touches no other test.
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keyId = "it-relay-" + Guid.NewGuid().ToString("N")[..8];
        await using (var cp = await rig.OpenAsync(ct))
        {
            var at = rig.Clock.UtcNow.AddDays(-30);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.signing_keys (id, key_id, purpose, public_key, valid_from, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, 'entitlement', $3, $4, $4, $5, $4, $5, 1)
                """, ct, Guid.CreateVersion7(at), keyId, signer.ExportSubjectPublicKeyInfo(), at, fx.Admin.Id);
        }

        var inst = rig.NewInstallation(RelayRig.NewCode());
        await rig.OpenWindowAsync(inst.Code, ct);
        Assert.Equal(HttpStatusCode.Created, (await inst.RegisterAsync(rig.Licence(inst.Code, signer: signer, keyId: keyId), ct: ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await inst.SendAsync(ct: ct)).Status);

        // Seven days without a licence refresh: sending stops until the licence is presented again.
        rig.Clock.Advance(PushRelayRules.LicenceMaxAge + TimeSpan.FromMinutes(1));
        Assert.Equal(PushRelayErrors.LicenceStale, Title(await inst.SendAsync(ct: ct)));
        Assert.Equal(HttpStatusCode.OK, (await inst.RegisterAsync(rig.Licence(inst.Code, signer: signer, keyId: keyId), ct: ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await inst.SendAsync(ct: ct)).Status);

        // The vendor revokes the key that signed the licence: sending stops at once.
        await using (var cp = await rig.OpenAsync(ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.signing_keys set revoked_at = $2 where key_id = $1", ct, keyId, rig.Clock.UtcNow);
        }

        Assert.Equal(PushRelayErrors.LicenceInvalid, Title(await inst.SendAsync(ct: ct)));

        // The vendor's own record of the customer: a newer licence it issued without the add-on stops the relay at once, and the old file cannot be presented again.
        using var other = rig.NewInstallation(RelayRig.NewCode());
        await rig.OpenWindowAsync(other.Code, ct);
        Assert.Equal(HttpStatusCode.Created, (await other.RegisterAsync(rig.Licence(other.Code), ct: ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await other.SendAsync(ct: ct)).Status);
        await using (var cp = await rig.OpenAsync(ct))
        {
            var now = rig.Clock.UtcNow;
            var tenant = Guid.CreateVersion7(now);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.tenants (id, code, name, region_code, deployment_type, country_code, size_profile, legal_hold, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, 'On-premises customer', 'pk-1', 'on_prem', 'PK', 'sme', false, 'active', $3, $4, $3, $4, 1)
                """, ct, tenant, other.Code, now, fx.Admin.Id);
            var claims = TenancyFixture.Claims(["hrm"]);
            claims["deployment"] = "on_prem";
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.entitlements (id, tenant_id, version, edition, claims, signature, signing_key_id, effective_from, expires_at, state_since, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, 2, 'business', $3::jsonb, $4, $5, $6, null, $7, 'active', $7, $8, $7, $8, 1)
                """, ct, Guid.CreateVersion7(now), tenant, claims.ToJsonString(), new byte[] { 1 }, fx.EntitlementKeyId, new DateOnly(2026, 11, 1), now, fx.Admin.Id);
        }

        Assert.Equal(PushRelayErrors.LicenceStale, Title(await other.SendAsync(ct: ct)));
        Assert.Equal(PushRelayErrors.LicenceOlder, Title(await other.RegisterAsync(rig.Licence(other.Code), ct: ct)));
        var renewed = await other.RegisterAsync(rig.Licence(other.Code, version: 2, mobileApps: false), ct: ct);
        Assert.Equal(PushRelayErrors.NotLicensed, Title(renewed));
        other.Dispose();
        inst.Dispose();
    }

    private async Task<Guid> LicenceIdAsync(string code) => await ScalarGuidAsync("select id from cp.push_relay_licences where licence_code = $1", code);

    private async Task<Guid> ScalarGuidAsync(string sql, object value)
    {
        await using var cp = await rig.OpenAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand(sql, cp);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = value });
        return (Guid)(await command.ExecuteScalarAsync(Ct))!;
    }
}
