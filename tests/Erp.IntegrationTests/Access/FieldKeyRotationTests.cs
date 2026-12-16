using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// FR-ADM-SEC-04 field-key rotation (slice S1.74a2, rulings R-1265, R-1380): on premises a tenant administrator asks, a second person approves, the worker's
/// job adds key version 2, switches new values to it and encrypts the existing values again in resumable chunks, leaving and counting a value a table refuses
/// to change or one that does not open with its column's purpose; every value stays readable; in SaaS the page shows status only.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class FieldKeyRotationTests(TenancyFixture fx)
{
    private const string Drafts = "/api/cfg/drafts";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FR_ADM_SEC_04_on_premises_a_field_key_rotation_approved_by_a_second_person_reencrypts_the_values_with_progress_and_keeps_them_readable()
    {
        byte[] fixtureKey;
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        await using (var command = new Npgsql.NpgsqlCommand("select public_key from cp.signing_keys where key_id = $1", cp))
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = fx.EntitlementKeyId });
            fixtureKey = (byte[])(await command.ExecuteScalarAsync(Ct))!;
        }

        var trust = EntitlementTrust.Of([(fx.EntitlementKeyId, fixtureKey, "entitlement")]);
        var h = await AccessHarness.ForTenantAsync(fx, "fk", new Dictionary<string, string?> { ["Deployment:Mode"] = DeploymentModes.OnPrem }, services => services.AddSingleton(trust));
        var maker = await h.UserAsync(Ct, null, "tenant_admin");
        var checker = await h.UserAsync(Ct, null, "tenant_admin");
        var clerk = await h.UserAsync(Ct, null, "employee");

        // Values under version 1: three drafts (one of them later locked by its table), and a value that has the field ciphertext's header but no valid seal.
        var drafts = new List<Guid>();
        foreach (var (user, n) in new[] { (maker, 1), (checker, 2), (clerk, 3) })
        {
            var saved = await h.PutAsync(user, Drafts, new { formKey = "hrm.hire", recordId = (Guid?)null, data = new { name = "Draft person " + n, cnic = "35202-000000" + n } }, Ct);
            Assert.True(saved.Status is HttpStatusCode.OK or HttpStatusCode.Created, saved.Body);
            drafts.Add(saved.Json.GetProperty("id").GetGuid());
        }

        var broken = Guid.CreateVersion7();
        await h.ExecAsync("""
            insert into cfg.form_drafts (id, user_id, form_key, record_id, data, expires_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'test.broken', null, $3, now() + interval '1 day', now(), $2, now(), $2)
            """, Ct, broken, maker, Broken());
        // A record its table will not let change (as an append-only or locked table would refuse it).
        await h.ExecAsync($"""
            create or replace function cfg.tg_test_locked_draft() returns trigger language plpgsql as $$
            begin if old.id = '{drafts[2]}'::uuid then raise exception 'locked record'; end if; return new; end $$;
            drop trigger if exists tg_test_locked_draft on cfg.form_drafts;
            create trigger tg_test_locked_draft before update on cfg.form_drafts for each row execute function cfg.tg_test_locked_draft();
            """, Ct);
        Assert.All((await VersionsAsync(h)).Values, v => Assert.Equal(1, v));

        // Only a holder of iam.keys.rotate asks, with a reason; the request waits for a second person and the asker cannot approve it (FR-XM-32).
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostAsync(clerk, "/api/iam/keys/field-key/rotation", new { reason = "yearly" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync(maker, "/api/iam/keys/field-key/rotation", new { reason = " " }, Ct)).Status);
        var held = await h.PostAsync(maker, "/api/iam/keys/field-key/rotation", new { reason = "yearly rotation" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostAsync(checker, "/api/iam/keys/field-key/rotation", new { reason = "again" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await h.PostAsync(maker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        var page = await h.GetAsync(maker, "/api/iam/keys", Ct);
        Assert.True(page.Json.GetProperty("fieldKeyRotationAllowed").GetBoolean());
        Assert.Equal("pending", page.Json.GetProperty("fieldKeyRotation").GetProperty("requestStatus").GetString());
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct)).Status);

        // The worker's job: on premises, waits no grace in the test, re-encrypts in chunks.
        var rig = await JobRig.ForExistingAsync(fx, h.Code, new TestClock(), Ct);
        void OnPremises(IServiceCollection s)
        {
            s.RemoveAll<ControlPlaneOptions>();
            s.AddSingleton(new ControlPlaneOptions { ConnectionString = fx.WorkerControlPlane, DeploymentMode = DeploymentModes.OnPrem, Trust = trust });
            s.AddSingleton(new FieldKeyRotationOptions(TimeSpan.Zero));
        }

        await rig.RunUntilIdleAsync(rig.Worker(extra: OnPremises), Ct);

        var index = await TenantFieldKeys.IndexAsync(fx.Secrets, h.Code, Ct);
        Assert.Equal((2, "1,2"), (index.Current, string.Join(',', index.Readable)));
        var versions = await VersionsAsync(h);
        Assert.Equal(2, versions[drafts[0]]);
        Assert.Equal(2, versions[drafts[1]]);
        Assert.Equal(1, versions[drafts[2]]); // its table refused the change: kept, readable with version 1
        Assert.Equal(1, versions[broken]);    // never a valid seal: kept as it was

        page = await h.GetAsync(maker, "/api/iam/keys", Ct);
        var rotation = page.Json.GetProperty("fieldKeyRotation");
        Assert.Equal(("approved", "succeeded", 100m), (rotation.GetProperty("requestStatus").GetString(), rotation.GetProperty("jobStatus").GetString(), rotation.GetProperty("progressPct").GetDecimal()));
        Assert.Equal((1, 2), (rotation.GetProperty("fromVersion").GetInt32(), rotation.GetProperty("toVersion").GetInt32()));
        Assert.True(rotation.GetProperty("reencrypted").GetInt64() >= 2);
        Assert.True(rotation.GetProperty("keptLocked").GetInt64() >= 1);
        Assert.True(rotation.GetProperty("keptUnreadable").GetInt64() >= 1);
        Assert.Equal("v2", page.Json.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("purpose").GetString() == "field_values").GetProperty("version").GetString());
        Assert.Equal(1L, await h.ScalarAsync<long>("select count(*) from aud.security_events where event_type = $1", Ct, FieldKeyRotationNames.Finished));

        // The job waits twice the hosts' key refresh in production (FieldKeyRotationOptions.Default); the test ran with no wait, so the API host forgets its keys
        // as it would at its next refresh.
        h.App.Services.GetRequiredService<FieldKeyCache>().Forget(h.Code);

        // Every value still opens: the re-encrypted ones with version 2, the kept one with version 1; a new value uses version 2.
        foreach (var (user, id, n) in new[] { (maker, drafts[0], 1), (checker, drafts[1], 2), (clerk, drafts[2], 3) })
        {
            var read = await h.GetAsync(user, $"{Drafts}/{id}", Ct);
            Assert.True(read.Status == HttpStatusCode.OK, read.Body);
            Assert.Contains("Draft person " + n, read.Body, StringComparison.Ordinal);
        }

        var fresh = await h.PutAsync(maker, Drafts, new { formKey = "hrm.leave", recordId = (Guid?)null, data = new { note = "after rotation" } }, Ct);
        Assert.Equal(2, (await VersionsAsync(h))[fresh.Json.GetProperty("id").GetGuid()]);

        // A run of the job not backed by a fresh approval (the job centre, or the same request again) is refused.
        await h.ExecAsync("update job.definitions set is_enabled = true where code = $1", Ct, FieldKeyRotationNames.Job); // the rig switched every schedule off
        var again = await rig.QueueAsync(FieldKeyRotationNames.Job, new { request_id = request.ToString("D") }, h.Code, ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(extra: OnPremises), Ct);
        // Refused (and refused again at each retry the manifest allows): nothing changes.
        Assert.Equal(FieldKeyRotationJob.NotApproved, await h.ScalarAsync<string>("select error from job.runs where id = $1", Ct, again));

        Assert.Equal(2, (await TenantFieldKeys.IndexAsync(fx.Secrets, h.Code, Ct)).Current);
        await h.ExecAsync("drop trigger if exists tg_test_locked_draft on cfg.form_drafts; drop function if exists cfg.tg_test_locked_draft();", Ct);
    }

    [Fact]
    public async Task FR_ADM_SEC_04_in_saas_the_keys_page_shows_status_only_and_a_rotation_is_refused()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "fs");
        var admin = await h.UserAsync(Ct, null, "tenant_admin");
        var refused = await h.PostAsync(admin, "/api/iam/keys/field-key/rotation", new { reason = "yearly" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.keys.vendor_managed"), (refused.Status, refused.Text("title")));
        var page = await h.GetAsync(admin, "/api/iam/keys", Ct);
        Assert.False(page.Json.GetProperty("fieldKeyRotationAllowed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, page.Json.GetProperty("fieldKeyRotation").ValueKind);
    }

    [Fact]
    public void FR_ADM_SEC_04_a_versioned_field_key_opens_every_version_and_never_changes_a_blind_index()
    {
        var v1 = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var v2 = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var before = new VersionedFieldEncryptor(new Dictionary<byte, byte[]> { [1] = v1 }, 1);
        var after = new VersionedFieldEncryptor(new Dictionary<byte, byte[]> { [1] = v1, [2] = v2 }, 2);
        var old = before.Encrypt("secret"u8, "cfg.form_drafts.data");
        var made = after.Encrypt("secret"u8, "cfg.form_drafts.data");
        Assert.Equal((byte?)1, VersionedFieldEncryptor.VersionOf(old));
        Assert.Equal((byte?)2, VersionedFieldEncryptor.VersionOf(made));
        Assert.Equal("secret"u8.ToArray(), after.Decrypt(old, "cfg.form_drafts.data"));
        Assert.Equal("secret"u8.ToArray(), after.Decrypt(made, "cfg.form_drafts.data"));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => before.Decrypt(made, "cfg.form_drafts.data"));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => after.Decrypt(made, "iam.mfa_devices.secret"));
        Assert.Equal(before.BlindIndex("35202"u8, "x.y.z"), after.BlindIndex("35202"u8, "x.y.z"));
        Assert.Throws<ArgumentException>(() => new VersionedFieldEncryptor(new Dictionary<byte, byte[]> { [2] = v2 }, 2));
    }

    private static byte[] Broken()
    {
        var value = new byte[42];
        value[0] = 1;
        value[1] = 1;
        return value;
    }

    private static async Task<Dictionary<Guid, int>> VersionsAsync(AccessHarness h)
    {
        var text = await h.ScalarAsync<string>("select coalesce(json_object_agg(id, get_byte(data, 1))::text, '{}') from cfg.form_drafts", Ct);
        return JsonSerializer.Deserialize<Dictionary<Guid, int>>(text!)!;
    }
}
