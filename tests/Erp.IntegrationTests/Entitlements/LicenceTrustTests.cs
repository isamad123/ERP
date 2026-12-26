using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Entitlements;

/// <summary>
/// Slice S1.74a-r1 (S1.74a2): licence ids and revocation (FR-KRN-ENT-10, R-1259), the vendor keys built into an on-premises release (FR-KRN-ENT-02, R-1255),
/// the deployment mode (FR-KRN-TEN-07, R-1253), the customer's licence upload (FR-KRN-ENT-08, R-1257) and clock rollback (FR-KRN-ENT-07, R-1256), against a
/// real control plane and real customer databases.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LicenceTrustTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> CustomerAsync(string prefix)
    {
        var code = prefix + Guid.NewGuid().ToString("N")[..6];
        fx.Track(code);
        await fx.Provisioner().ProvisionAsync(fx.Admin, fx.Request(code, null), null, Ct);
        return code;
    }

    private static EntitlementPayload Payload(string code, int version, Guid? licenceId, string deployment = "saas", DateOnly? to = null)
    {
        var claims = TenancyFixture.Claims(["hrm"]);
        claims["deployment"] = deployment;
        return new EntitlementPayload(code, version, "business", new DateOnly(2026, 11, 1), to, claims, licenceId);
    }

    private async Task<byte[]> FixtureKeyAsync()
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand("select public_key from cp.signing_keys where key_id = $1", cp);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = fx.EntitlementKeyId });
        return (byte[])(await command.ExecuteScalarAsync(Ct))!;
    }

    private ControlPlaneOptions OnPrem(EntitlementTrust trust) => new() { ConnectionString = fx.Options.ConnectionString, DeploymentMode = DeploymentModes.OnPrem, Trust = trust };

    private async Task<string> StateAsync(string code)
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        var tenant = (await TenantDirectory.FindByCodeAsync(cp, code, Ct))!;
        return Erp.Kernel.Infrastructure.Entitlements.LicenceSnapshots.Compute(tenant.Entitlements, "Asia/Karachi", fx.Clock.UtcNow, Erp.Kernel.Infrastructure.Entitlements.LicenceSnapshots.TryParse, tenant.LicenceTimeSeen).State;
    }

    private async Task<long> SecurityEventsAsync(string code, string type)
    {
        await using var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct);
        return await TenancyFixture.CountAsync(owner, "select count(*) from aud.security_events where event_type = $1", Ct, type);
    }

    // ------------------------------------------------------------------ FR-KRN-ENT-10

    [Fact]
    public async Task FR_KRN_ENT_10_every_signed_file_has_a_unique_licence_id_kept_with_the_entitlement_and_the_file_rebuilt_from_it_still_verifies()
    {
        var code = await CustomerAsync("li");
        var licenceId = Guid.CreateVersion7();
        await new EntitlementApplier(fx.Options, fx.Secrets, fx.Clock, fx.Migrations).ApplyAsync(fx.Admin, code, fx.Sign(Payload(code, 2, licenceId)), Ct);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal(licenceId.ToString(), await TenancyFixture.ScalarTextAsync(cp,
                "select e.licence_id::text from cp.entitlements e join cp.tenants t on t.id = e.tenant_id where t.code = $1 and e.version = 2", Ct, code));
        }

        // The file the licence loop and the push relay rebuild from the stored row carries the id, so its signature still holds.
        var rebuilt = SignedEntitlement.Parse((await new LicenceMaintenance(fx.Options, fx.Secrets, fx.Clock).LicenceFileAsync(code, Ct))!);
        Assert.Equal(licenceId, rebuilt.Payload.LicenceId);
        Assert.True(rebuilt.Verify(await FixtureKeyAsync()));

        // A second file can never reuse the id (database rule), and a file signed before licence ids (version 1) still verified at provisioning.
        var duplicate = await Assert.ThrowsAnyAsync<Exception>(() =>
            new EntitlementApplier(fx.Options, fx.Secrets, fx.Clock, fx.Migrations).ApplyAsync(fx.Admin, code, fx.Sign(Payload(code, 3, licenceId)), Ct));
        Assert.Contains("uq_entitlements_licence_id", duplicate.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_KRN_ENT_10_a_revoked_licence_is_refused_at_apply_and_a_verified_list_makes_the_licence_in_force_read_only_never_locked_until_a_new_file()
    {
        var code = await CustomerAsync("lr");
        var applier = new EntitlementApplier(fx.Options, fx.Secrets, fx.Clock, fx.Migrations);
        var inForce = Guid.CreateVersion7();
        await applier.ApplyAsync(fx.Admin, code, fx.Sign(Payload(code, 2, inForce)), Ct);
        Assert.Equal(LicenceStates.Active, await StateAsync(code));

        // The vendor's revocation key: its own purpose; a list signed with the entitlement key is refused.
        using var listKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var listKeyId = "rv-" + Guid.NewGuid().ToString("N")[..8];
        await new ControlPlaneAdmin(fx.Options, fx.Secrets, fx.Clock).AddSigningKeyAsync(fx.Admin, listKeyId, "revocation", listKey.ExportSubjectPublicKeyInfo(), Ct);
        var revocations = new LicenceRevocations(fx.Options, fx.Secrets, fx.Clock);
        var extra = Guid.CreateVersion7();
        var list = LicenceRevocations.SignList([new RevokedLicence(inForce, fx.Clock.UtcNow), new RevokedLicence(extra, fx.Clock.UtcNow)], fx.Clock.UtcNow, listKeyId, listKey.ExportECPrivateKeyPem());
        var wrongKey = LicenceRevocations.SignList([new RevokedLicence(inForce, fx.Clock.UtcNow)], fx.Clock.UtcNow, fx.EntitlementKeyId, listKey.ExportECPrivateKeyPem());
        Assert.Contains("not a registered revocation key", (await Assert.ThrowsAsync<InvalidOperationException>(() => revocations.ApplyListAsync(wrongKey, Ct))).Message, StringComparison.Ordinal);
        var tampered = list.Replace(extra.ToString(), Guid.CreateVersion7().ToString(), StringComparison.Ordinal);
        Assert.Contains("signature is not valid", (await Assert.ThrowsAsync<InvalidOperationException>(() => revocations.ApplyListAsync(tampered, Ct))).Message, StringComparison.Ordinal);

        var applied = await revocations.ApplyListAsync(list, Ct);
        Assert.Equal(2, applied.Listed);
        Assert.Contains(code, applied.CustomersNowReadOnly);
        Assert.Equal(LicenceStates.ReadOnly, await StateAsync(code));
        Assert.Equal(1, await SecurityEventsAsync(code, LicenceEvents.Revoked));
        Assert.Empty((await revocations.ApplyListAsync(list, Ct)).CustomersNowReadOnly); // applied again: nothing announced twice

        // Read-only, never locked: the licence loop records read-only, and the customer's data is all there.
        var refresh = Assert.Single(await new LicenceMaintenance(fx.Options, fx.Secrets, fx.Clock).RunAsync(code, Ct));
        Assert.True(refresh.Error is null, refresh.Error);
        Assert.Equal(LicenceStates.ReadOnly, refresh.State);

        // The revoked file is refused wherever it is presented; the vendor's next file (a new id) restores full use.
        Assert.Contains("revoked", (await Assert.ThrowsAsync<InvalidOperationException>(() => applier.ApplyAsync(fx.Admin, code, fx.Sign(Payload(code, 3, inForce)), Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("revoked", (await Assert.ThrowsAsync<InvalidOperationException>(() => applier.ApplyAsync(fx.Admin, code, fx.Sign(Payload(code, 3, extra)), Ct))).Message, StringComparison.Ordinal);
        await applier.ApplyAsync(fx.Admin, code, fx.Sign(Payload(code, 3, Guid.CreateVersion7())), Ct);
        Assert.Equal(LicenceStates.Active, await StateAsync(code));
    }

    [Fact]
    public async Task FR_KRN_ENT_10_the_issuer_revokes_an_id_once_and_a_revoked_signing_key_refuses_every_file_it_signed()
    {
        var code = await CustomerAsync("lk");
        var licenceId = Guid.CreateVersion7();
        var revocations = new LicenceRevocations(fx.Options, fx.Secrets, fx.Clock);
        Assert.True(await revocations.RevokeAsync(fx.Admin, licenceId, "re-issued after hardware change", Ct));
        Assert.False(await revocations.RevokeAsync(fx.Admin, licenceId, "again", Ct));
        Assert.Contains(await revocations.RevokedAsync(Ct), r => r.LicenceId == licenceId);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal("issuer", await TenancyFixture.ScalarTextAsync(cp, "select source from cp.licence_revocations where licence_id = $1", Ct, licenceId));
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'licence.revoke' and details ->> 'licence_id' = $1", Ct, licenceId.ToString()));
        }

        // A signing key of its own, then revoked: a file it signed is refused.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keyId = "kr-" + Guid.NewGuid().ToString("N")[..8];
        await new ControlPlaneAdmin(fx.Options, fx.Secrets, fx.Clock).AddSigningKeyAsync(fx.Admin, keyId, "entitlement", key.ExportSubjectPublicKeyInfo(), Ct);
        Assert.True(await revocations.RevokeKeyAsync(fx.Admin, keyId, Ct));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => new EntitlementApplier(fx.Options, fx.Secrets, fx.Clock, fx.Migrations)
            .ApplyAsync(fx.Admin, code, fx.Sign(Payload(code, 2, Guid.CreateVersion7()), key, keyId), Ct));
        Assert.Contains("revoked", refused.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ FR-KRN-ENT-02 and FR-KRN-TEN-07

    [Fact]
    public async Task FR_KRN_ENT_02_on_premises_a_licence_verifies_only_with_a_vendor_key_built_into_the_release_and_the_repository_ships_none()
    {
        Assert.Equal(0, EntitlementTrust.Embedded.Count);
        var code = await CustomerAsync("lt");

        // The key is registered in this database, but not built in: refused (fail closed).
        var empty = new EntitlementApplier(OnPrem(EntitlementTrust.Of([])), fx.Secrets, fx.Clock, fx.Migrations);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => empty.ApplyAsync(fx.Admin, code, fx.Sign(Payload(code, 2, Guid.CreateVersion7(), "on_prem")), Ct));
        Assert.Contains("built into this release", refused.Message, StringComparison.Ordinal);

        // Built in: accepted; a revocation key of the same id is not an entitlement key.
        var trust = EntitlementTrust.Of([(fx.EntitlementKeyId, await FixtureKeyAsync(), "entitlement")]);
        var applied = await new EntitlementApplier(OnPrem(trust), fx.Secrets, fx.Clock, fx.Migrations).ApplyAsync(fx.Admin, code, fx.Sign(Payload(code, 2, Guid.CreateVersion7(), "on_prem")), Ct);
        Assert.Equal(2, applied.Version);
        var asRevocation = EntitlementTrust.Of([(fx.EntitlementKeyId, await FixtureKeyAsync(), "revocation")]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new EntitlementApplier(OnPrem(asRevocation), fx.Secrets, fx.Clock, fx.Migrations)
            .ApplyAsync(fx.Admin, code, fx.Sign(Payload(code, 3, Guid.CreateVersion7(), "on_prem")), Ct));

        // A trust file with a broken key is refused when read, not at the first licence.
        Assert.Throws<CryptographicException>(() => EntitlementTrust.Parse("""{"keys":[{"key_id":"k","public_key":"AAAA"}]}"""));
    }

    [Fact]
    public async Task FR_KRN_TEN_07_on_premises_provisioning_serves_one_customer_and_the_licence_deployment_must_match_the_installation()
    {
        var trust = EntitlementTrust.Of([(fx.EntitlementKeyId, await FixtureKeyAsync(), "entitlement")]);

        // This control plane already serves customers: an on-premises installation refuses a second one.
        var code = "lp" + Guid.NewGuid().ToString("N")[..6];
        fx.Track(code);
        var request = fx.Request(code, null) with { SignedEntitlementJson = fx.Sign(Payload(code, 1, Guid.CreateVersion7(), "on_prem")) };
        var second = await Assert.ThrowsAsync<InvalidOperationException>(() => new TenantProvisioner(OnPrem(trust), fx.Secrets, fx.Clock, fx.Migrations).ProvisionAsync(fx.Admin, request, null, Ct));
        Assert.Contains("exactly one", second.Message, StringComparison.Ordinal);

        // A SaaS licence on premises, and an on-premises licence in SaaS, are refused.
        var saasLicence = fx.Request(code, null);
        Assert.Contains("deployment 'saas'", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TenantProvisioner(OnPrem(trust), fx.Secrets, fx.Clock, fx.Migrations).ProvisionAsync(fx.Admin, saasLicence, null, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("deployment 'on_prem'", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fx.Provisioner().ProvisionAsync(fx.Admin, request, null, Ct))).Message, StringComparison.Ordinal);
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        Assert.Equal(0, await TenancyFixture.CountAsync(cp, "select count(*) from cp.tenants where code = $1", Ct, code));
        Assert.Equal(DeploymentModes.Saas, DeploymentModes.FromSetting(null));
        Assert.Throws<InvalidOperationException>(() => DeploymentModes.FromSetting("onprem"));
    }

    // ------------------------------------------------------------------ FR-KRN-ENT-09

    [Fact]
    public async Task FR_KRN_ENT_09_a_release_newer_than_the_maintenance_date_is_refused_by_the_check_and_by_migrate_and_the_installed_version_keeps_working()
    {
        var code = await CustomerAsync("lm");
        var (version, releasedOn) = Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseMaintenance.Shipped;
        var today = LicenceStates.Today(fx.Clock.UtcNow, LicenceStates.Zone("Asia/Karachi"));
        await fx.SetClaimAsync(code, "term", Term(releasedOn.AddDays(-1)), Ct);
        var check = Assert.Single(await Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseMaintenance.CheckAllAsync(fx.Options, today, Ct), c => c.Code == code);
        Assert.True(check.Blocked);
        Assert.Equal(version, check.ReleaseVersion);

        // migrate, the second line: refused, nothing changed, the database stays ready and keeps serving.
        var outcome = Assert.Single(await new FleetMigratorFor(fx).MigrateAsync(code));
        Assert.False(outcome.Succeeded);
        Assert.StartsWith(Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseMaintenance.Refusal, outcome.Error, StringComparison.Ordinal);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal("ready", await TenancyFixture.ScalarTextAsync(cp,
                "select d.status from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'production'", Ct, code));
        }

        // Maintenance up to the release day, or no maintenance date at all, is not blocked.
        await fx.SetClaimAsync(code, "term", Term(releasedOn), Ct);
        Assert.False(Assert.Single(await Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseMaintenance.CheckAllAsync(fx.Options, today, Ct), c => c.Code == code).Blocked);
        await fx.SetClaimAsync(code, "term", null, Ct);
        Assert.False(Assert.Single(await Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseMaintenance.CheckAllAsync(fx.Options, today, Ct), c => c.Code == code).Blocked);
        Assert.True(Assert.Single(await new FleetMigratorFor(fx).MigrateAsync(code)).Succeeded);

        // Review L7: provisioning refuses a licence whose maintenance ended before this release, and registers nothing.
        var fresh = "lp" + Guid.NewGuid().ToString("N")[..6];
        fx.Track(fresh);
        var claims = TenancyFixture.Claims(["hrm"]);
        claims["term"] = Term(releasedOn.AddDays(-1));
        var lapsed = fx.Request(fresh) with { SignedEntitlementJson = fx.Sign(new EntitlementPayload(fresh, 1, "business", new DateOnly(2026, 11, 1), null, claims)) };
        Assert.StartsWith(Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseMaintenance.Refusal,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => fx.Provisioner().ProvisionAsync(fx.Admin, lapsed, null, Ct))).Message, StringComparison.Ordinal);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal(0, await TenancyFixture.CountAsync(cp, "select count(*) from cp.tenants where code = $1", Ct, fresh));
        }
    }

    private static System.Text.Json.Nodes.JsonObject Term(DateOnly maintenanceEnds) =>
        new() { ["maintenance_expires_at"] = maintenanceEnds.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) };

    private sealed class FleetMigratorFor(TenancyFixture fx)
    {
        public Task<IReadOnlyList<Erp.Kernel.Infrastructure.ControlPlane.Migration.TenantMigrationOutcome>> MigrateAsync(string code) =>
            new Erp.Kernel.Infrastructure.ControlPlane.Migration.FleetMigrator(fx.Options, fx.Secrets, fx.Clock, fx.Migrations).MigrateAsync(fx.Admin, code, Ct);
    }

    // ------------------------------------------------------------------ FR-KRN-ENT-08

    [Fact]
    public async Task FR_KRN_ENT_08_an_administrator_uploads_a_new_licence_file_that_is_in_force_at_the_next_request_even_while_locked()
    {
        var trust = EntitlementTrust.Of([(fx.EntitlementKeyId, await FixtureKeyAsync(), "entitlement")]);
        var h = await AccessHarness.ForTenantAsync(fx, "lu", new Dictionary<string, string?> { ["Deployment:Mode"] = DeploymentModes.OnPrem },
            services => services.AddSingleton(trust));
        var admin = await h.UserAsync(Ct, null, "tenant_admin");
        var clerk = await h.UserAsync(Ct, null, "employee");
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            var version = int.Parse(await TenancyFixture.ScalarTextAsync(cp,
                "select max(e.version)::text from cp.entitlements e join cp.tenants t on t.id = e.tenant_id where t.code = $1", Ct, h.Code), System.Globalization.CultureInfo.InvariantCulture);

            // Locked: the end date long past. The upload still answers (that is how a lapsed customer recovers).
            await TenancyFixture.ExecAsync(cp, "update cp.entitlements e set expires_at = date '2026-01-31' from cp.tenants t where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')", Ct, h.Code);
            TenancyFixture.ForgetCachedHosts(h.App);
            Assert.Contains("locked", (await h.GetAsync(admin, "/api/cfg/licence", Ct)).Body, StringComparison.Ordinal);
            // Review S1.74d3 M1: the page offers the upload by the installation's own mode, also when no licence verifies.
            Assert.True((await h.GetAsync(admin, "/api/cfg/licence", Ct)).Json.GetProperty("onPremises").GetBoolean());

            var next = version + 1;
            var file = fx.Sign(Payload(h.Code, next, Guid.CreateVersion7(), "on_prem"));
            Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(h, clerk, file)).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(h, admin, "not a licence")).Status);
            var lower = await UploadAsync(h, admin, fx.Sign(Payload(h.Code, version, Guid.CreateVersion7(), "on_prem")));
            Assert.Equal(HttpStatusCode.BadRequest, lower.Status);
            Assert.Contains("errors.licence.upload_refused", lower.Body, StringComparison.Ordinal);
            using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(h, admin, fx.Sign(Payload(h.Code, next, Guid.CreateVersion7(), "on_prem"), stranger))).Status);

            var ok = await UploadAsync(h, admin, file);
            Assert.True(ok.Status == HttpStatusCode.OK, ok.Body);
            var page = await h.GetAsync(admin, "/api/cfg/licence", Ct); // the next request, no restart and no cache wait
            Assert.Contains("\"active\"", page.Body, StringComparison.Ordinal);
            Assert.Contains("\"version\":" + next.ToString(System.Globalization.CultureInfo.InvariantCulture), page.Body, StringComparison.Ordinal);
        }

        Assert.Equal(1, await SecurityEventsAsync(h.Code, LicenceEvents.Uploaded));
    }

    // ------------------------------------------------------------------ FR-ADM-PLT-12

    [Fact]
    public async Task FR_ADM_PLT_12_the_diagnostic_bundle_lists_versions_licence_health_and_job_failures_without_values_and_is_on_premises_only()
    {
        var trust = EntitlementTrust.Of([(fx.EntitlementKeyId, await FixtureKeyAsync(), "entitlement")]);
        var h = await AccessHarness.ForTenantAsync(fx, "dg", new Dictionary<string, string?> { ["Deployment:Mode"] = DeploymentModes.OnPrem }, services => services.AddSingleton(trust));
        var admin = await h.UserAsync(Ct, null, "tenant_admin");
        var clerk = await h.UserAsync(Ct, null, "employee");
        const string marker = "PERSONAL-VALUE-MARKER-4417";
        await using (var owner = await fx.OpenTenantAsync(h.Code, "owner", Ct))
        {
            await TenancyFixture.ExecAsync(owner, "insert into job.runs (id, definition_id, status, priority, attempt, error, finished_at, created_at, created_by, updated_at, updated_by, row_version) select $1, (select id from job.definitions limit 1), 'failed', 0, 1, $2, now(), now(), $3, now(), $3, 1",
                Ct, Guid.CreateVersion7(), "boom " + marker, Guid.Empty);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync(clerk, "/api/cfg/diagnostics", Ct)).Status);
        using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(h.Code), h.Token(admin));
        using var response = await client.GetAsync("/api/cfg/diagnostics", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes));
        string[] expected = ["environment.json", "health.json", "job-failures.json", "licence.json", "manifest.json", "setting-keys.json", "versions.json"];
        Assert.Equal(expected, zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToArray());
        var texts = zip.Entries.ToDictionary(e => e.FullName, e => new StreamReader(e.Open()).ReadToEnd());
        Assert.All(texts.Values, t => Assert.DoesNotContain(marker, t, StringComparison.Ordinal));
        Assert.All(texts.Values, t => Assert.DoesNotContain("\"signature\"", t, StringComparison.OrdinalIgnoreCase)); // the release check's "signatureValid" is a yes or no, not a value
        Assert.Contains("on_prem", texts["environment.json"], StringComparison.Ordinal);
        Assert.Contains("\"failed\": 1", texts["job-failures.json"], StringComparison.Ordinal);
        Assert.Contains("iam.device.max_per_user", texts["setting-keys.json"], StringComparison.Ordinal);

        // The manifest names every other part with its hash.
        var manifest = System.Text.Json.JsonDocument.Parse(texts["manifest.json"]).RootElement.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(expected.Where(n => n != "manifest.json").Order(StringComparer.Ordinal), manifest.Select(f => f.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
        foreach (var f in manifest)
        {
            var entry = zip.GetEntry(f.GetProperty("name").GetString()!)!;
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            Assert.Equal(f.GetProperty("sha256").GetString(), Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(ms.ToArray())));
        }
    }

    [Fact]
    public async Task FR_ADM_PLT_12_a_saas_installation_refuses_the_diagnostic_bundle()
    {
        var h = await AccessHarness.ForAsync(fx);
        var admin = await h.UserAsync(Ct, null, "tenant_admin");
        var answer = await h.GetAsync(admin, "/api/cfg/diagnostics", Ct);
        Assert.Equal(HttpStatusCode.Conflict, answer.Status);
        Assert.Contains("errors.diagnostics.on_premises_only", answer.Body, StringComparison.Ordinal);
    }

    private static async Task<Answer> UploadAsync(AccessHarness h, Guid user, string file)
    {
        using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(h.Code), h.Token(user));
        using var form = new MultipartFormDataContent();
        var content = new StringContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        form.Add(content, "file", "licence.json");
        using var response = await client.PostAsync("/api/cfg/licence/file", form, Ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    // ------------------------------------------------------------------ FR-KRN-ENT-07

    [Fact]
    public async Task FR_KRN_ENT_07_a_stored_licence_changed_after_signing_is_found_at_start_and_the_worker_runs_none_of_that_customers_licensed_jobs()
    {
        var rig = await Erp.IntegrationTests.Jobs.JobRig.StartAsync(fx, "lv", Ct);
        await using var worker = rig.Worker();
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            // Changed in the database after signing: a raised company limit nobody signed.
            await TenancyFixture.ExecAsync(cp, """
                update cp.entitlements e set claims = jsonb_set(claims, '{limits,companies}', '999'::jsonb) from cp.tenants t
                where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')
                """, Ct, rig.Code);
        }

        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            var tenant = (await TenantDirectory.FindByCodeAsync(cp, rig.Code, Ct))!;
            Assert.Contains("does not match its signature", await StoredLicenceCheck.ProblemAsync(fx.Options, tenant, fx.Clock.UtcNow, Ct), StringComparison.Ordinal);
        }

        // Review S1.74a2 M1: the maintenance check reads only a row that verifies: the changed row blocks a release (the request side: the next test).
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            var tenant = (await TenantDirectory.FindByCodeAsync(cp, rig.Code, Ct))!;
            var maintenance = await Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseMaintenance.CheckAsync(fx.Options, tenant, DateOnly.FromDateTime(fx.Clock.UtcNow.UtcDateTime), Ct);
            Assert.True(maintenance.Blocked && maintenance.Unverified);
            Assert.Contains(await Erp.Kernel.Infrastructure.ControlPlane.Releases.ReleaseMaintenance.CheckAllAsync(fx.Options, DateOnly.FromDateTime(fx.Clock.UtcNow.UtcDateTime), Ct),
                m => m.Code == rig.Code && m.Unverified);
        }

        var check = new LicenceStartupCheck(fx.Options, fx.Secrets, fx.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<LicenceStartupCheck>.Instance);
        Assert.Contains(rig.Code, await check.RunAsync(Ct));
        Assert.Contains(rig.Code, await check.RunAsync(Ct));
        Assert.Equal(1, await SecurityEventsAsync(rig.Code, LicenceStartupCheck.Event)); // once per stored row, however often the hosts start

        var run = await rig.QueueAsync("test.rows", new { rows = 10 }, ct: Ct);
        await rig.PollAsync(worker, Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal("queued", await rig.StatusAsync(run, Ct)); // a licensed job of a full licence: not run

        await fx.ResignAsync(rig.Code, Ct); // the vendor's file again: verified, and the job runs
        await rig.PollAsync(worker, Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal("succeeded", await rig.StatusAsync(run, Ct));
    }

    [Fact]
    public async Task FR_KRN_ENT_07_review_M1_a_licence_row_changed_after_signing_gives_no_licence_to_web_requests_until_the_vendor_file_is_applied_again()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "lm");
        var admin = await h.UserAsync(Ct, null, "tenant_admin");
        Assert.Contains("\"active\"", (await h.GetAsync(admin, "/api/cfg/licence", Ct)).Body, StringComparison.Ordinal);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            // A later end date than the vendor signed, written straight into the control plane (a valid licence otherwise).
            await TenancyFixture.ExecAsync(cp, """
                update cp.entitlements e set expires_at = date '2099-12-31' from cp.tenants t
                where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')
                """, Ct, h.Code);
        }

        TenancyFixture.ForgetCachedHosts(h.App);
        var page = await h.GetAsync(admin, "/api/cfg/licence", Ct);
        Assert.Contains("\"locked\"", page.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("2099-12-31", page.Body, StringComparison.Ordinal);

        await fx.ResignAsync(h.Code, Ct); // the vendor's signature over the row again (as applying the vendor's file would)
        TenancyFixture.ForgetCachedHosts(h.App);
        var renewed = (await h.GetAsync(admin, "/api/cfg/licence", Ct)).Body;
        Assert.Contains("\"active\"", renewed, StringComparison.Ordinal);
        Assert.Contains("2099-12-31", renewed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_KRN_ENT_07_a_clock_turned_back_is_recorded_once_a_day_with_an_alert_and_the_licence_is_worked_out_at_the_highest_time_seen()
    {
        var code = await CustomerAsync("lc");
        var clock = new DayClock();
        var start = clock.UtcNow;
        var first = Assert.Single(await new LicenceMaintenance(fx.Options, fx.Secrets, clock).RunAsync(code, Ct));
        Assert.True(first.Error is null, first.Error);
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.tenants where code = $1 and licence_time_seen >= $2", Ct, code, start));
        }

        Assert.Equal(0, await SecurityEventsAsync(code, LicenceEvents.ClockRollback));

        // Turned back three days: recorded (critical, with an alert) and the high-water marks never move back.
        clock.UtcNow = start.AddDays(-3);
        await new LicenceMaintenance(fx.Options, fx.Secrets, clock).RunAsync(code, Ct);
        await new LicenceMaintenance(fx.Options, fx.Secrets, clock).RunAsync(code, Ct);
        Assert.Equal(1, await SecurityEventsAsync(code, LicenceEvents.ClockRollback));
        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            Assert.Equal(1, await TenancyFixture.CountAsync(owner, "select count(*) from aud.security_events where event_type = $1 and severity = 'critical'", Ct, LicenceEvents.ClockRollback));
            Assert.Equal(1, await TenancyFixture.CountAsync(owner, "select count(*) from job.outbox_messages where event_type = 'kernel.alert.raised' and payload -> 'details' ->> 'event_type' = $1", Ct, LicenceEvents.ClockRollback));
            Assert.Equal(1, await TenancyFixture.CountAsync(owner, "select count(*) from meta.local_entitlement where highest_time_seen >= $1", Ct, start));
        }

        // The licence is worked out at the highest time: turning the clock back never revives an expired licence.
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            var tenant = (await TenantDirectory.FindByCodeAsync(cp, code, Ct))!;
            Assert.True(tenant.LicenceTimeSeen >= start);
            var today = LicenceStates.Today(start, LicenceStates.Zone("Asia/Karachi"));
            var ended = tenant.Entitlements.Select(e => e with { ExpiresAt = today.AddDays(-400) }).ToList();
            var atRolledClock = Erp.Kernel.Infrastructure.Entitlements.LicenceSnapshots.Compute(ended, "Asia/Karachi", clock.UtcNow.AddDays(-400), Erp.Kernel.Infrastructure.Entitlements.LicenceSnapshots.TryParse, tenant.LicenceTimeSeen);
            Assert.Equal(LicenceStates.Locked, atRolledClock.State);
            Assert.Equal(today, atRolledClock.Today);
        }

        Assert.True(ClockRollback.IsRolledBack(start, start.AddMinutes(6)));
        Assert.False(ClockRollback.IsRolledBack(start, start.AddMinutes(4)));
    }

    [Fact]
    public async Task FR_KRN_ENT_07_review_M5_a_clock_set_ahead_by_mistake_is_put_right_by_an_approved_reset_and_a_later_rollback_is_still_found()
    {
        var code = await CustomerAsync("lr");
        var clock = new DayClock();
        var start = clock.UtcNow;
        var resets = new ClockReset(fx.Options, fx.Secrets, clock);
        var requests = new PlatformRequests(fx.Options, clock, null!, new TenantLifecycle(fx.Options, clock), new EntitlementApplier(fx.Options, fx.Secrets, clock, fx.Migrations));
        var approver = await PlatformPersonAsync();
        async Task ApproveAsync(Guid id, PlatformActor who, bool done) =>
            Assert.Equal(done, (await requests.ApproveAsync(new PlatformCaller(who.Id, Guid.NewGuid(), who.Email, "Person", who.Role), id, "ok", PlatformRequestInfo.CommandLine, Ct)).Done);

        Assert.Null(Assert.Single(await new LicenceMaintenance(fx.Options, fx.Secrets, clock).RunAsync(code, Ct)).Error);
        Assert.Contains("nothing to reset", (await Assert.ThrowsAsync<InvalidOperationException>(() => resets.AskAsync(fx.Admin, code, "no jump", Ct))).Message, StringComparison.Ordinal);

        // The clock is set 30 days ahead: the marks and an audit entry follow it. Put right, the licence is worked out 30 days ahead (the tamper check).
        var ahead = start.AddDays(30);
        clock.UtcNow = ahead;
        await new LicenceMaintenance(fx.Options, fx.Secrets, clock).RunAsync(code, Ct);
        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            await TenancyFixture.ExecAsync(owner, "select aud.append_security_event($1, $2, 'test.written_ahead', null, 'test', 'info', '{}'::jsonb, $3)", Ct,
                Guid.CreateVersion7(ahead), ahead, Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId);
        }

        clock.UtcNow = start.AddHours(1);
        await new LicenceMaintenance(fx.Options, fx.Secrets, clock).RunAsync(code, Ct);
        Assert.Equal(1, await SecurityEventsAsync(code, LicenceEvents.ClockRollback));
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.True((await TenantDirectory.FindByCodeAsync(cp, code, Ct))!.LicenceTimeSeen >= ahead);
        }

        // Asked, then applied only with another platform admin's approval, and only within 24 hours of it.
        var first = await resets.AskAsync(fx.Admin, code, "server clock was set a month ahead", Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => resets.AskAsync(fx.Admin, code, "again", Ct));
        await ApproveAsync(first, fx.Admin, done: false); // nobody decides their own request
        Assert.Contains("No approved", (await Assert.ThrowsAsync<InvalidOperationException>(() => resets.ApplyAsync(fx.Admin, code, Ct))).Message, StringComparison.Ordinal);
        await ApproveAsync(first, approver, done: true);
        clock.UtcNow = start.AddHours(26);
        await Assert.ThrowsAsync<InvalidOperationException>(() => resets.ApplyAsync(fx.Admin, code, Ct));

        var second = await resets.AskAsync(fx.Admin, code, "asked again after the approval lapsed", Ct);
        await ApproveAsync(second, approver, done: true);
        var outcome = await resets.ApplyAsync(fx.Admin, code, Ct);
        Assert.Equal(second, outcome.RequestId);
        Assert.Equal(clock.UtcNow, outcome.ResetAt);
        Assert.True(outcome.IgnoredUpTo >= ahead);
        await Assert.ThrowsAsync<InvalidOperationException>(() => resets.ApplyAsync(fx.Admin, code, Ct)); // applied once

        // Recorded: a critical security event naming who asked and who approved, the platform audit, the request applied.
        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            Assert.Equal(1, await TenancyFixture.CountAsync(owner, """
                select count(*) from aud.security_events where event_type = $1 and severity = 'critical' and details ->> 'requested_by' = $2 and details ->> 'approved_by' = $3
                """, Ct, LicenceEvents.ClockReset, fx.Admin.Id.ToString(), approver.Id.ToString()));
            Assert.Equal(1, await TenancyFixture.CountAsync(owner, "select count(*) from meta.local_entitlement where highest_time_seen = $1", Ct, clock.UtcNow));
        }

        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_requests where id = $1 and status = 'applied'", Ct, second));
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'licence.clock_reset' and platform_user_id = $1", Ct, fx.Admin.Id));
        }

        // The licence is worked out at the real time again: the entry written ahead stays but no longer counts, and no rollback is recorded.
        await new LicenceMaintenance(fx.Options, fx.Secrets, clock).RunAsync(code, Ct);
        Assert.Equal(1, await SecurityEventsAsync(code, LicenceEvents.ClockRollback));
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            var seen = (await TenantDirectory.FindByCodeAsync(cp, code, Ct))!.LicenceTimeSeen;
            Assert.True(seen < ahead && seen >= clock.UtcNow, $"licence time seen {seen:O}");
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.tenants where code = $1", Ct, code));
        }

        await using (var owner = await fx.OpenTenantAsync(code, TenantLogins.Owner, Ct))
        {
            Assert.Equal(1, await TenancyFixture.CountAsync(owner, "select count(*) from aud.security_events where event_type = 'test.written_ahead'", Ct));
        }

        // The tamper check is unchanged: a clock turned back after the reset is found and recorded again.
        clock.UtcNow = start.AddDays(3);
        await new LicenceMaintenance(fx.Options, fx.Secrets, clock).RunAsync(code, Ct);
        clock.UtcNow = start.AddDays(2);
        await new LicenceMaintenance(fx.Options, fx.Secrets, clock).RunAsync(code, Ct);
        Assert.Equal(2, await SecurityEventsAsync(code, LicenceEvents.ClockRollback));
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.True((await TenantDirectory.FindByCodeAsync(cp, code, Ct))!.LicenceTimeSeen >= start.AddDays(3));
        }
    }

    private async Task<PlatformActor> PlatformPersonAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(now);
        var email = $"reset-{Guid.NewGuid():N}"[..24] + "@vendor.test";
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        await TenancyFixture.ExecAsync(cp, """
            insert into cp.platform_users (id, email, display_name, role, mfa_enrolled, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'Reset test', $4, true, 'active', $3, $1, $3, $1)
            """, Ct, id, email, now, PlatformRoles.PlatformAdmin);
        return new PlatformActor(id, email, PlatformRoles.PlatformAdmin);
    }
}
