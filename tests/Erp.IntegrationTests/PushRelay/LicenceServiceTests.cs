using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Notifications.Push.Relay;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.PushRelay;

/// <summary>
/// FR-KRN-ENT-11 (slice S1.74a2, rulings R-1260, R-1378): optional online activation and usage reporting, off by default and enabled only with the customer's
/// consent. The vendor's licence service on the real relay deployment and login (<see cref="RelayRig"/>), and the installation's client against a stand-in vendor
/// that checks every signature with the relay's own code, on a real on-premises customer whose consent is given and withdrawn through the settings API.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LicenceServiceTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EntitlementPayload Payload(string code, int version, Guid? licenceId)
    {
        var claims = TenancyFixture.Claims(["hrm"]);
        claims["deployment"] = "on_prem";
        claims["addons"] = new JsonArray("mobile.apps");
        return new EntitlementPayload(code, version, "business", new DateOnly(2026, 11, 1), null, claims, licenceId);
    }

    private static string? Title(Answer a) => a.Body.Length > 0 && JsonNode.Parse(a.Body) is JsonObject o ? o["title"]?.GetValue<string>() : null;

    // ------------------------------------------------------------------ vendor side

    [Fact]
    public async Task FR_KRN_ENT_11_the_vendor_answers_a_signed_installation_with_its_newest_licence_and_records_only_counts()
    {
        await using var rig = await RelayRig.StartAsync(fx, Ct, new Dictionary<string, string?> { ["LicenceService:Enabled"] = "true" });
        using var inst = rig.NewInstallation(RelayRig.NewCode());
        await rig.OpenWindowAsync(inst.Code, Ct);
        Assert.Equal(HttpStatusCode.Created, (await inst.RegisterAsync(rig.Licence(inst.Code), ct: Ct)).Status);
        Task<Answer> Post(string path, object body, string? nonce = null) => rig.PostAsync(path, RelayRig.Json(body), inst.KeyId, inst.Key, nonce: nonce, ct: Ct);

        // The vendor holds no record of this customer yet: nothing to answer, and it says so.
        var l1 = Guid.CreateVersion7();
        Assert.Equal(LicenceServiceErrors.CustomerUnknown, Title(await Post(LicenceServiceProtocol.ActivationPath, new { licence_id = l1.ToString(), version = 1 })));

        // The vendor's record: versions 1 and 2 issued, version 3 issued and then revoked.
        var l2 = Guid.CreateVersion7();
        var l3 = Guid.CreateVersion7();
        // The vendor records the customer's issued files with `licence record` (review M2): no database, verified with the vendor's keys; version 3 is later revoked.
        var records = new LicenceRecords(fx.Options, rig.Clock);
        var files = new Dictionary<int, SignedEntitlement>();
        foreach (var (version, id) in new[] { (1, l1), (2, l2), (3, l3) })
        {
            var text = fx.Sign(Payload(inst.Code, version, id));
            files[version] = SignedEntitlement.Parse(text);
            var recorded = await records.RecordAsync(fx.Admin, inst.Code, "On-premises customer", "PK", "pk-1", "sme", text, Ct);
            Assert.Equal((version == 1, version, "active", false), (recorded.CustomerAdded, recorded.Version, recorded.Status, recorded.AlreadyRecorded));
        }

        Assert.True((await records.RecordAsync(fx.Admin, inst.Code, null, null, null, null, files[3].ToFileJson(), Ct)).AlreadyRecorded); // the same file again: nothing changes
        Assert.Contains("not newer", (await Assert.ThrowsAsync<InvalidOperationException>(() => records.RecordAsync(fx.Admin, inst.Code, null, null, null, null, fx.Sign(Payload(inst.Code, 2, Guid.CreateVersion7())), Ct))).Message,
            StringComparison.Ordinal);
        Assert.Contains("SaaS customer", (await Assert.ThrowsAsync<InvalidOperationException>(() => records.RecordAsync(fx.Admin, fx.CodeA, null, null, null, null,
            fx.Sign(Payload(fx.CodeA, 99, Guid.CreateVersion7())), Ct))).Message, StringComparison.Ordinal);
        await new LicenceRevocations(fx.Options, fx.Secrets, rig.Clock).RevokeAsync(fx.Admin, l3, "test", Ct);
        Guid tenantId;
        await using (var cp = await rig.OpenAsync(Ct))
        {
            tenantId = Guid.Parse(await TenancyFixture.ScalarTextAsync(cp, "select id::text from cp.tenants where code = $1 and deployment_type = 'on_prem'", Ct, inst.Code));
        }

        // Activation: the newest file not revoked, exactly as the vendor signed it (it verifies with the vendor key); nothing when the installation has it already.
        var answer = await Post(LicenceServiceProtocol.ActivationPath, new { licence_id = l1.ToString(), version = 1 });
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var newest = SignedEntitlement.Parse(JsonNode.Parse(answer.Body)!["file"]!.GetValue<string>());
        Assert.Equal((2, l2), (newest.Payload.Version, newest.Payload.LicenceId));
        Assert.Equal(files[2].Signature, newest.Signature);
        Assert.True(newest.Verify(await FixtureKeyAsync()), "the file rebuilt from the vendor's record verifies with the vendor key");
        var current = await Post(LicenceServiceProtocol.ActivationPath, new { licence_id = l2.ToString(), version = 2 });
        Assert.Equal(HttpStatusCode.OK, current.Status);
        Assert.Null(JsonNode.Parse(current.Body)!["file"]);

        // A licence id the vendor never issued to this customer, and a body with anything more than the id and version, are refused.
        Assert.Equal(LicenceServiceErrors.LicenceUnknown, Title(await Post(LicenceServiceProtocol.ActivationPath, new { licence_id = Guid.CreateVersion7().ToString(), version = 1 })));
        Assert.Equal(LicenceServiceErrors.BodyInvalid, Title(await Post(LicenceServiceProtocol.ActivationPath, new { licence_id = l1.ToString(), version = 1, company = "Acme" })));

        // Usage: the month's counts land on the vendor's record of the customer; a repeat never lowers them.
        var report = await Post(LicenceServiceProtocol.UsagePath, new { period = "202612", readings = new { active_users = 7, companies = 2 } });
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        Assert.Equal(HttpStatusCode.OK, (await Post(LicenceServiceProtocol.UsagePath, new { period = "202612", readings = new { active_users = 5 } })).Status);
        await using (var cp = await rig.OpenAsync(Ct))
        {
            Assert.Equal("active_users=7,companies=2", await TenancyFixture.ScalarTextAsync(cp,
                "select string_agg(meter_key || '=' || value, ',' order by meter_key) from cp.usage_meters where tenant_id = $1 and period = '202612'", Ct, tenantId));
            Assert.Equal(2L, await TenancyFixture.CountAsync(cp,
                "select count(*) from cp.platform_audit where action = 'licence_service.usage' and tenant_id = $1", Ct, tenantId));
        }

        // Counts only: a name, a value of the business, an unknown meter, a negative or broken count is refused before anything is written.
        foreach (object bad in new object[]
                 {
                     new { period = "202612", readings = new { active_users = 1 }, users = new[] { "Ayesha Khan" } },
                     new { period = "202612", readings = new { payroll_total = 1_000_000 } },
                     new { period = "202612", readings = new { active_users = -1 } },
                     new { period = "202612", readings = new { active_users = "seven" } },
                     new { period = "2026-12", readings = new { active_users = 1 } },
                 })
        {
            Assert.Equal(LicenceServiceErrors.BodyInvalid, Title(await Post(LicenceServiceProtocol.UsagePath, bad)));
        }

        // The relay's signature rules hold: a replayed nonce, a wrong key and no signature are refused.
        var nonce = RelayRig.NewNonce();
        Assert.Equal(HttpStatusCode.OK, (await Post(LicenceServiceProtocol.ActivationPath, new { licence_id = l2.ToString(), version = 2 }, nonce)).Status);
        Assert.Equal(PushRelayErrors.Replayed, Title(await Post(LicenceServiceProtocol.ActivationPath, new { licence_id = l2.ToString(), version = 2 }, nonce)));
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(PushRelayErrors.SignatureInvalid, Title(await rig.PostAsync(LicenceServiceProtocol.UsagePath, RelayRig.Json(new { period = "202612", readings = new { active_users = 99 } }),
            inst.KeyId, stranger, ct: Ct)));
        using (var client = TenancyFixture.Client(rig.H.App, TenancyFixture.ConsoleHost))
        using (var response = await client.PostAsync(LicenceServiceProtocol.UsagePath, new StringContent("{}", Encoding.UTF8, "application/json"), Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        // Review L5: a licence the vendor blocked at the relay neither activates nor reports; unblocked, it does again.
        await using (var cp = await rig.OpenAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.push_relay_licences set status = 'blocked', blocked_at = $2 where licence_code = $1", Ct, inst.Code, rig.Clock.UtcNow);
        }

        Assert.Equal(PushRelayErrors.LicenceBlocked, Title(await Post(LicenceServiceProtocol.ActivationPath, new { licence_id = l2.ToString(), version = 2 })));
        Assert.Equal(PushRelayErrors.LicenceBlocked, Title(await Post(LicenceServiceProtocol.UsagePath, new { period = "202612", readings = new { active_users = 99 } })));
        await using (var cp = await rig.OpenAsync(Ct))
        {
            Assert.Equal("7", await TenancyFixture.ScalarTextAsync(cp, "select value::text from cp.usage_meters where tenant_id = $1 and period = '202612' and meter_key = 'active_users'", Ct, tenantId));
            await TenancyFixture.ExecAsync(cp, "update cp.push_relay_licences set status = 'active', blocked_at = null where licence_code = $1", Ct, inst.Code);
        }

        Assert.Equal(HttpStatusCode.OK, (await Post(LicenceServiceProtocol.ActivationPath, new { licence_id = l2.ToString(), version = 2 })).Status);

        // A revoked key stops both at once.
        await using (var cp = await rig.OpenAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, "update cp.push_relay_installations set revoked_at = $2 where key_id = $1", Ct, inst.KeyId, rig.Clock.UtcNow.AddMinutes(-1));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(LicenceServiceProtocol.ActivationPath, new { licence_id = l2.ToString(), version = 1 })).Status);
    }

    [Fact]
    public async Task FR_KRN_ENT_11_the_vendor_licence_service_is_off_unless_the_vendor_switches_it_on()
    {
        await using var rig = await RelayRig.StartAsync(fx, Ct);
        using var inst = rig.NewInstallation(RelayRig.NewCode());
        var answer = await rig.PostAsync(LicenceServiceProtocol.UsagePath, RelayRig.Json(new { period = "202612", readings = new { active_users = 1 } }), inst.KeyId, inst.Key, ct: Ct);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, LicenceServiceErrors.NotConfigured), (answer.Status, Title(answer)));
    }

    // ------------------------------------------------------------------ installation side

    /// <summary>A stand-in for the vendor: checks each request's signature with the relay's code and answers what the test sets.</summary>
    private sealed class Vendor(byte[] publicKey) : HttpMessageHandler
    {
        public List<(string Path, JsonObject Body)> Requests { get; } = [];

        public string? NewerFile { get; set; }

        public string? RevocationList { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                // The vendor's published, signed revocation list: a plain file, not a signed request.
                return RevocationList is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(RevocationList, Encoding.UTF8, "application/json") };
            }

            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            string One(string name) => request.Headers.GetValues(name).Single();
            var signed = PushRelayProtocol.StringToSign("POST", request.RequestUri!.AbsolutePath, One(PushRelayProtocol.KeyHeader),
                long.Parse(One(PushRelayProtocol.TimeHeader), System.Globalization.CultureInfo.InvariantCulture), One(PushRelayProtocol.NonceHeader), body);
            Assert.True(PushRelayProtocol.Verify(publicKey, signed, Convert.FromBase64String(One(PushRelayProtocol.SignatureHeader))), "the installation signs every request");
            Requests.Add((request.RequestUri.AbsolutePath, JsonNode.Parse(body)!.AsObject()));
            object answer = request.RequestUri.AbsolutePath == LicenceServiceProtocol.ActivationPath
                ? new { file = NewerFile, version = NewerFile is null ? (int?)null : SignedEntitlement.Parse(NewerFile).Payload.Version }
                : new { period = "x", recorded = 1 };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task FR_KRN_ENT_11_nothing_leaves_an_installation_without_consent_given_by_two_people_and_withdrawal_is_immediate()
    {
        using var revocationKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var revocationKeyId = "rev-" + Guid.NewGuid().ToString("N")[..8];
        var trust = EntitlementTrust.Of([(fx.EntitlementKeyId, await FixtureKeyAsync(), "entitlement"), (revocationKeyId, revocationKey.ExportSubjectPublicKeyInfo(), "revocation")]);
        var h = await AccessHarness.ForTenantAsync(fx, "lo", new Dictionary<string, string?> { ["Deployment:Mode"] = DeploymentModes.OnPrem },
            services => services.AddSingleton(trust));
        var maker = await h.UserAsync(Ct, null, "tenant_admin");
        var checker = await h.UserAsync(Ct, null, "tenant_admin");

        // The installation key registered at the relay (an active key in the secret store) and a stand-in vendor.
        var relay = PushRelayClientOptions.From("https://" + TenancyFixture.ConsoleHost + "/", "push/relay/lo-" + Guid.NewGuid().ToString("N")[..8])!;
        var key = InstallationKey.Generate() with { State = InstallationKey.Active };
        await new InstallationKeyStore(relay, fx.Secrets).PutAsync(key, Ct);
        var vendor = new Vendor(key.PublicKey());
        var options = new ControlPlaneOptions { ConnectionString = fx.Options.ConnectionString, DeploymentMode = DeploymentModes.OnPrem, Trust = trust };
        using var online = new LicenceOnline(options, fx.Secrets, fx.Clock, fx.Migrations, relay, vendor,
            revocationList: new Uri("https://" + TenancyFixture.ConsoleHost + "/licence-revocations.json"));
        var revoked = Guid.CreateVersion7(); // some other installation's licence
        vendor.RevocationList = LicenceRevocations.SignList([new RevokedLicence(revoked, fx.Clock.UtcNow)], fx.Clock.UtcNow, revocationKeyId, revocationKey.ExportPkcs8PrivateKeyPem());

        // Off by default: nothing is sent and nothing is recorded.
        var off = Assert.Single(await online.RunAsync(h.Code, force: true, Ct));
        Assert.Equal((LicenceServiceStates.Off, LicenceServiceStates.Off), (off.Activation, off.Usage));
        Assert.Empty(vendor.Requests);

        // Switching on waits for a second administrator; the held request names who asked and who approved (the customer's consent).
        foreach (var setting in new[] { LicenceConsent.OnlineActivation, LicenceConsent.UsageReporting })
        {
            var held = await h.PutAsync(maker, "/api/cfg/settings/" + setting, new { layer = "tenant", scopeId = (Guid?)null, value = true, reason = "consent of the board" }, Ct);
            Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
            Assert.Equal(0L, await h.ScalarAsync<long>("select count(*) from cfg.setting_values where setting_key = $1", Ct, setting)); // nothing in force before the approval
            var request = held.Json.GetProperty("requestId").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct)).Status);
            Assert.Equal(maker + "/" + checker, await h.ScalarAsync<string>("select requested_by::text || '/' || decided_by::text from iam.maker_checker_requests where id = $1", Ct, request));
        }

        Assert.Empty(vendor.Requests);

        // Consent given: the installed licence id and version go out, and the newer file the vendor answers is taken exactly as an upload is.
        int installed;
        Guid? installedId;
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            var tenant = (await Erp.Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, h.Code, Ct))!;
            var newest = tenant.Entitlements.OrderByDescending(e => e.Version).First();
            (installed, installedId) = (newest.Version, newest.LicenceId);
            await UsageMeters.RecordAsync(cp, null, tenant.TenantId, "202612", [new(UsageMeters.ActiveUsers, 12), new(UsageMeters.Companies, 3)], fx.Clock.UtcNow,
                BaselineSeed.SystemUserId, Ct);
            await UsageMeters.RecordAsync(cp, null, tenant.TenantId, UsageMeters.Period(DateOnly.FromDateTime(fx.Clock.UtcNow.UtcDateTime)),
                [new(UsageMeters.ActiveUsers, 12), new(UsageMeters.Companies, 3)], fx.Clock.UtcNow, BaselineSeed.SystemUserId, Ct);
        }

        var next = installed + 1;
        vendor.NewerFile = fx.Sign(Payload(h.Code, next, Guid.CreateVersion7()));
        var on = Assert.Single(await online.RunAsync(h.Code, force: true, Ct));
        Assert.True(on.Error is null, on.Error);
        Assert.Equal((LicenceServiceStates.Applied, LicenceServiceStates.Reported, (int?)next), (on.Activation, on.Usage, on.AppliedVersion));
        var activation = vendor.Requests.Single(r => r.Path == LicenceServiceProtocol.ActivationPath).Body;
        Assert.Equal(["licence_id", "version"], activation.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal((installedId?.ToString(), installed), (activation["licence_id"]?.GetValue<string>(), activation["version"]!.GetValue<int>()));

        // The usage report carries the month and counts only.
        var usage = vendor.Requests.Single(r => r.Path == LicenceServiceProtocol.UsagePath).Body;
        Assert.Equal(["period", "readings"], usage.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.All(usage["readings"]!.AsObject(), r => Assert.Contains(r.Key, LicenceServiceProtocol.Meters));
        Assert.Equal(12, usage["readings"]!["active_users"]!.GetValue<long>());
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal(next.ToString(System.Globalization.CultureInfo.InvariantCulture), await TenancyFixture.ScalarTextAsync(cp,
                "select max(e.version)::text from cp.entitlements e join cp.tenants t on t.id = e.tenant_id where t.code = $1", Ct, h.Code));
        }

        // With activation's consent the vendor's signed revocation list is read and applied, as `licence revocation-list apply` would.
        var activationEvent = JsonNode.Parse((await h.ScalarAsync<string>("select details::text from aud.security_events where event_type = $1", Ct, LicenceEvents.OnlineActivation))!)!;
        Assert.Equal("applied:1/1", activationEvent["revocation_list"]!.GetValue<string>());
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal(1L, await TenancyFixture.CountAsync(cp, "select count(*) from cp.licence_revocations where licence_id = $1 and source = 'list'", Ct, revoked));
        }

        // Each step is in the customer's security events with what was sent; it runs at most once a day.
        Assert.Equal(1L, await h.ScalarAsync<long>("select count(*) from aud.security_events where event_type = $1", Ct, LicenceEvents.OnlineActivation));
        var recorded = JsonNode.Parse((await h.ScalarAsync<string>("select details::text from aud.security_events where event_type = $1", Ct, LicenceEvents.UsageReported))!)!;
        Assert.Equal(12, recorded["counts"]!["active_users"]!.GetValue<long>());
        var again = Assert.Single(await online.RunAsync(h.Code, force: false, Ct));
        Assert.Equal((null, null), (again.Activation, again.Usage));
        Assert.Equal(2, vendor.Requests.Count);

        // A file the installation would refuse from a person (another customer's) is refused from the vendor too, and said so.
        vendor.NewerFile = fx.Sign(Payload("zz" + h.Code, next + 1, Guid.CreateVersion7()));
        Assert.Equal(LicenceServiceStates.ApplyRefused, Assert.Single(await online.RunAsync(h.Code, force: true, Ct)).Activation);

        // Withdrawing consent is immediate (no second person) and nothing more is sent.
        foreach (var setting in new[] { LicenceConsent.OnlineActivation, LicenceConsent.UsageReporting })
        {
            var withdrawn = await h.PutAsync(maker, "/api/cfg/settings/" + setting, new { layer = "tenant", scopeId = (Guid?)null, value = false, reason = "withdrawn" }, Ct);
            Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        }

        var sent = vendor.Requests.Count;
        var after = Assert.Single(await online.RunAsync(h.Code, force: true, Ct));
        Assert.Equal((LicenceServiceStates.Off, LicenceServiceStates.Off), (after.Activation, after.Usage));
        Assert.Equal(sent, vendor.Requests.Count);
    }

    private async Task<byte[]> FixtureKeyAsync()
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand("select public_key from cp.signing_keys where key_id = $1", cp);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = fx.EntitlementKeyId });
        return (byte[])(await command.ExecuteScalarAsync(Ct))!;
    }
}
