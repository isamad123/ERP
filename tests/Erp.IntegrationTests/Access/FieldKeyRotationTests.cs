using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Hrm.Infrastructure.Access;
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
        // R-2158: evidence whose table refuses every new value: rows of each column the modules name as never changed.
        var evidence = await EvidenceAsync(h);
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

        // The worker's job, on premises, one row a chunk. Review M4: it switches only when every process that serves the customer acknowledges the new version.
        // Here a second server keeps its own copy of the secrets (it never reads version 2); the API host's own acknowledgement is set aside for the test.
        await h.ExecAsync("delete from iam.field_key_hosts", Ct);
        await h.ExecAsync("""
            insert into iam.field_key_hosts (id, host_id, key_version, readable_max, seen_at, created_at, created_by, updated_at, updated_by)
            values (gen_random_uuid(), 'server-2:own-secrets', 1, 1, now(), now(), $1, now(), $1)
            """, Ct, maker);
        var rig = await JobRig.ForExistingAsync(fx, h.Code, new TestClock(), Ct);
        // Review M6: the worker stops after the first re-encrypted chunk, and (review S1.81b-r1 L4) again after the first counted column, where the order of a rotation differs from the
        // order by name; each time the retry resumes from the checkpoint.
        var firstCounted = FieldKeyRotationJob.Order(Lists(), null).Count - Lists().Sum(l => l.NeverChanged.Count);
        var (stopFirst, stopCounted) = (true, true);
        var steps = new System.Collections.Concurrent.ConcurrentBag<int>(); // the column of every committed step: one per row here, one in all for a counted column
        Task StepAsync(int column)
        {
            steps.Add(column);
            var stop = (stopFirst, stopCounted && column == firstCounted);
            (stopFirst, stopCounted) = (false, stopCounted && column != firstCounted);
            return stop == (false, false) ? Task.CompletedTask : throw new InvalidOperationException("worker stopped");
        }

        void OnPremises(IServiceCollection s)
        {
            s.RemoveAll<ControlPlaneOptions>();
            s.AddSingleton(new ControlPlaneOptions { ConnectionString = fx.WorkerControlPlane, DeploymentMode = DeploymentModes.OnPrem, Trust = trust });
            s.AddSingleton(new FieldKeyRotationOptions(TimeSpan.Zero, TimeSpan.FromMinutes(3), ChunkRows: 1,
                AfterChunk: (column, _) => StepAsync(column)));
        }

        var worker = rig.Worker(extra: OnPremises);
        await rig.RunUntilIdleAsync(worker, Ct);
        var run = Guid.Parse((await h.ScalarAsync<string>("select r.id::text from job.runs r join job.definitions d on d.id = r.definition_id where d.code = $1", Ct, FieldKeyRotationNames.Job))!);
        Assert.Equal(FieldKeyRotationOptions.HostsNotReady, await h.ScalarAsync<string>("select error from job.runs where id = $1", Ct, run));
        Assert.Contains(await rig.LogsAsync(run, Ct), l => l.Contains("server-2:own-secrets", StringComparison.Ordinal));
        // Review S1.74d3 M6: the page says why it stopped and when it tries again, not "running".
        var stuck = (await h.GetAsync(await h.UserAsync(Ct, null, "tenant_admin"), "/api/iam/keys", Ct)).Json.GetProperty("fieldKeyRotation");
        Assert.Equal(("queued", FieldKeyRotationOptions.HostsNotReady, JsonValueKind.String), (stuck.GetProperty("jobStatus").GetString(), stuck.GetProperty("errorKey").GetString(), stuck.GetProperty("nextTryAt").ValueKind));
        var waiting = await TenantFieldKeys.IndexAsync(fx.Secrets, h.Code, Ct);
        Assert.Equal((1, "1,2"), (waiting.Current, string.Join(',', waiting.Readable))); // version 2 readable everywhere it is shared, used nowhere yet
        Assert.All((await VersionsAsync(h)).Values, v => Assert.Equal(1, v));

        // The second server gets the shared secrets and acknowledges; the retry resumes (no third version), switches, and the worker stops after one chunk.
        // (The attempt that only waited is taken off the count: the job allows three, and this test stops it twice more.)
        await h.ExecAsync("update job.runs set attempt = 0 where id = $1", Ct, run);
        await h.ExecAsync("update iam.field_key_hosts set readable_max = 2, key_version = 2, seen_at = now() where host_id = 'server-2:own-secrets'", Ct);
        rig.Clock.Advance(TimeSpan.FromSeconds(61));
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal("queued", await rig.StatusAsync(run, Ct));
        Assert.Equal(2, (await TenantFieldKeys.IndexAsync(fx.Secrets, h.Code, Ct)).Current);
        // One row handled (re-encrypted, or left and counted: the harness's customer also holds other tests' values, so the first row may be one the job must leave).
        Assert.Equal(1L, await HandledSoFarAsync(h, run));

        // The next attempt resumes after that row, goes through every column that can change, counts the first of the others and stops there.
        rig.Clock.Advance(TimeSpan.FromSeconds(301));
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal("queued", await rig.StatusAsync(run, Ct));
        Assert.Equal((firstCounted, false), (steps.Max(), stopCounted));

        // The last attempt goes on with the next counted column, in the order the rotation began with: every value is handled once.
        rig.Clock.Advance(TimeSpan.FromSeconds(301));
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal("succeeded", await rig.StatusAsync(run, Ct));
        var index = await TenantFieldKeys.IndexAsync(fx.Secrets, h.Code, Ct);
        Assert.Equal((2, "1,2"), (index.Current, string.Join(',', index.Readable)));
        var versions = await VersionsAsync(h);
        Assert.Equal(2, versions[drafts[0]]);
        Assert.Equal(2, versions[drafts[1]]);
        Assert.Equal(1, versions[drafts[2]]); // its table refused the change: kept, readable with version 1
        Assert.Equal(1, versions[broken]);    // never a valid seal: kept as it was

        // R-2158: the evidence was counted in one step a column, never tried row by row, and only after every other column. What the report says was left is exactly what is left: a rotation
        // that lost its order at the second stop would have counted a column twice or not at all.
        var order = FieldKeyRotationJob.Order(Lists(), null);
        Assert.Equal(Lists().SelectMany(l => l.NeverChanged).Order(StringComparer.Ordinal), order.Skip(firstCounted));
        Assert.All(Enumerable.Range(firstCounted, order.Count - firstCounted), i => Assert.Equal(1, steps.Count(s => s == i)));
        Assert.Equal(await ValuesAsync(h, 1), await HandledSoFarAsync(h, run) - await ReencryptedSoFarAsync(h, run));
        Assert.Equal(await ValuesAsync(h, 2), await ReencryptedSoFarAsync(h, run)); // counted once each: every version-2 value now is one the job re-encrypted

        page = await h.GetAsync(maker, "/api/iam/keys", Ct);
        var rotation = page.Json.GetProperty("fieldKeyRotation");
        Assert.Equal(("approved", "succeeded", 100m), (rotation.GetProperty("requestStatus").GetString(), rotation.GetProperty("jobStatus").GetString(), rotation.GetProperty("progressPct").GetDecimal()));
        Assert.Equal((1, 2), (rotation.GetProperty("fromVersion").GetInt32(), rotation.GetProperty("toVersion").GetInt32()));
        Assert.True(rotation.GetProperty("reencrypted").GetInt64() >= 2);
        Assert.True(rotation.GetProperty("keptLocked").GetInt64() >= 1 + evidence);
        Assert.True(rotation.GetProperty("keptUnreadable").GetInt64() >= 1);
        Assert.Equal("v2", page.Json.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("purpose").GetString() == "field_values").GetProperty("version").GetString());
        Assert.Equal(1L, await h.ScalarAsync<long>("select count(*) from aud.security_events where event_type = $1", Ct, FieldKeyRotationNames.Finished));

        // The API host's acknowledgement was set aside above; it reads the index again at its next refresh (within a minute), here at once.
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

    private static List<FieldKeyColumns> Lists() =>
        [Erp.Kernel.Infrastructure.Jobs.KernelJobs.FieldKeyColumns, .. new ServiceCollection().AddHrmAccess().Select(d => d.ImplementationInstance).OfType<FieldKeyColumns>()];

    /// <summary>Rows of every column that is said never to change, with a value under version 1; each table is asked to take a new one and refuses. How many there are.</summary>
    private static async Task<long> EvidenceAsync(AccessHarness h)
    {
        var company = await h.CompanyAsync(Ct);
        var value = new byte[60];
        (value[0], value[1]) = (1, 1);
        var opened = h.Clock.UtcNow.AddHours(-3);
        var session = (await h.RowAsync("hrm.trail_sessions", company, new Dictionary<string, object?>
        {
            ["session_date"] = DateOnly.FromDateTime(opened.UtcDateTime), ["opened_at"] = opened, ["must_close_at"] = opened.AddHours(9), ["must_close_reason"] = "shift_end", ["closed_at"] = null, ["close_reason"] = null,
            ["forgotten"] = false, ["points_count"] = 3, ["refused_count"] = 0,
        }, Ct))["id"];
        await h.ExecAsync("""
            insert into hrm.trail_points (id, company_id, session_id, employment_id, session_date, captured_at, received_at, position, accuracy_m, mock_reported, device_risk, retention_until, created_at, created_by)
            select gen_random_uuid(), company_id, id, employment_id, session_date, opened_at + g * interval '10 minutes', now(), $2, 5, false, false, session_date + 30, now(), created_by
            from hrm.trail_sessions, generate_series(1, 3) g where id = $1
            """, Ct, session, value);
        await h.RowAsync("hrm.payment_lines", company, new Dictionary<string, object?> { ["account_number"] = value, ["iban"] = value }, Ct);
        await h.RowAsync("hrm.geo_fences", company, new Dictionary<string, object?> { ["geometry"] = value }, Ct);
        await h.RowAsync("hrm.location_evidence", company, new Dictionary<string, object?> { ["position"] = value, ["retention_until"] = new DateOnly(2090, 1, 1), ["purged_at"] = null, ["purge_reason"] = null }, Ct);
        var rows = 0L;
        foreach (var column in Lists().SelectMany(l => l.NeverChanged))
        {
            var (table, name) = (column[..column.LastIndexOf('.')], column[(column.LastIndexOf('.') + 1)..]);
            var here = await h.ScalarAsync<long>($"select count(*) from {table} where {name} is not null", Ct);
            Assert.True(here > 0, column + " has no row to ask");
            rows += here;
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => h.ExecAsync($"update {table} set {name} = set_byte({name}, 1, 2) where {name} is not null", Ct));
        }

        return rows;
    }

    [Fact]
    public async Task FR_ADM_SEC_04_R_2158_a_count_may_take_longer_than_the_customer_connection_allows_a_statement()
    {
        // Review S1.81b-r1 L1: the server's own limit, which every customer connection carries, here half a second instead of thirty.
        var h = await AccessHarness.ForTenantAsync(fx, "fkt");
        await EvidenceAsync(h);
        await using var owner = await h.OwnerAsync(ct: Ct);
        await using var limited = Npgsql.NpgsqlDataSource.Create(new Npgsql.NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = owner.Database, Options = "-c statement_timeout=500", Pooling = false });
        const string Table = "\"hrm\".\"trail_points\"";
        await using var hold = await owner.BeginTransactionAsync(Ct);
        await using (var take = new Npgsql.NpgsqlCommand($"lock table {Table} in access exclusive mode", owner, hold))
        {
            await take.ExecuteNonQueryAsync(Ct);
        }

        var count = FieldKeyRotationJob.CountAsync(new Limited(limited), (Table, "\"position\""), 2, Ct);
        await using (var watch = await h.OwnerAsync(ct: Ct))
        {
            await using var waiting = new Npgsql.NpgsqlCommand("select count(*) from pg_locks where not granted and relation = 'hrm.trail_points'::regclass", watch);
            while ((long)(await waiting.ExecuteScalarAsync(Ct))! == 0)
            {
                Assert.False(count.IsCompleted, "the count did not wait for the table");
                await Task.Delay(20, Ct);
            }
        }

        // An ordinary statement that begins to wait after the count is stopped by the server's limit; the count, which has waited longer, is not.
        await using (var plain = limited.CreateCommand($"select count(*) from {Table}"))
        {
            Assert.Equal("57014", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => plain.ExecuteScalarAsync(Ct))).SqlState);
        }

        Assert.False(count.IsCompleted);
        await hold.RollbackAsync(Ct);
        Assert.Equal(await h.ScalarAsync<long>("select count(*) from hrm.trail_points where get_byte(position, 1) = 1", Ct), await count);
    }

    /// <summary>A customer connection with its own limits.</summary>
    private sealed class Limited(System.Data.Common.DbDataSource source) : Erp.BuildingBlocks.Application.Tenancy.ITenantConnectionProvider
    {
        public System.Data.Common.DbDataSource DataSource => source;
    }

    [Fact]
    public void FR_ADM_SEC_04_R_2158_a_rotation_that_has_begun_keeps_its_order_and_a_new_column_comes_after_it()
    {
        FieldKeyColumns[] lists = [new("a", ["t.b.x", "t.a.x"]) { NeverChanged = ["t.a.x"] }, new("b", ["t.c.x"])];
        Assert.Equal(["t.b.x", "t.c.x", "t.a.x"], FieldKeyRotationJob.Order(lists, null));
        Assert.Equal(["t.a.x", "t.b.x", "t.c.x"], FieldKeyRotationJob.Order(lists, new FieldKeyRotationJob.RotationState { Column = 1 })); // begun before R-2158: by name
        Assert.Equal(["t.c.x", "t.b.x", "t.a.x"], FieldKeyRotationJob.Order(lists, new FieldKeyRotationJob.RotationState { Column = 1, Columns = ["t.c.x", "t.b.x"] }));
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

    /// <summary>The job's count of re-encrypted values, from its checkpoint.</summary>
    private static async Task<long> HandledSoFarAsync(AccessHarness h, Guid run) =>
        long.Parse((await h.ScalarAsync<string>("""
            select ((checkpoint ->> 'Reencrypted')::bigint + (checkpoint ->> 'KeptLocked')::bigint + (checkpoint ->> 'KeptUnreadable')::bigint)::text from job.runs where id = $1
            """, Ct, run))!, System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<long> ReencryptedSoFarAsync(AccessHarness h, Guid run) =>
        long.Parse((await h.ScalarAsync<string>("select checkpoint ->> 'Reencrypted' from job.runs where id = $1", Ct, run))!, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Values of a version in every column a rotation covers (kernel and HR lists), before anything new is written.</summary>
    private static async Task<long> ValuesAsync(AccessHarness h, int version)
    {
        var columns = Lists().SelectMany(c => c.Columns);
        long total = 0;
        foreach (var parts in columns.Select(c => c.Split('.')))
        {
            if (await h.ScalarAsync<bool>("select exists (select 1 from information_schema.columns where table_schema = $1 and table_name = $2 and column_name = $3)", Ct, parts[0], parts[1], parts[2]))
            {
                total += await h.ScalarAsync<long>($"select count(*) from \"{parts[0]}\".\"{parts[1]}\" where length(\"{parts[2]}\") >= 30 and get_byte(\"{parts[2]}\", 0) = 1 and get_byte(\"{parts[2]}\", 1) = $1", Ct, version);
            }
        }

        return total;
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
