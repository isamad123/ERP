using System.Net;
using System.Text.RegularExpressions;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using static Erp.IntegrationTests.Packs.PackTestSupport;

namespace Erp.IntegrationTests.Packs;

/// <summary>
/// Statutory table versions through a pack (slice S1.36b, R-405; FR-HRM-POL-04, PAY-21, GHR-08, FR-XM-05): the pack object type <c>statutory_table</c> installs a tenant-wide
/// version with its rows and ends the version in force at its start, a staged release shows the change before the upgrade, an upgrade rewrites a version no run used,
/// a release that drops it deletes it and gives its days back, and a version that is in force refuses a changed value (a correction is a new version).
/// <para><b>Every table and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>); no shipped pack carries a statutory table (AS-4, R-002, R-235).</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class StatutoryTablePackTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Packs = "/api/cfg/packs";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await KeyAsync(fx);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<T> ScalarAsync<T>(string code, string sql, params object[] values)
    {
        await using var c = await _h.OwnerAsync(code, Ct);
        return await AccessHarness.ScalarAsync<T>(c, sql, Ct, values);
    }

    // TEST ONLY, fictional rows.
    private static object Slab(decimal topRate) => new
    {
        kind = "slab", description = new { en = "TEST ONLY fictional slabs", ur = "صرف آزمائش" },
        rows = new object[] { new { seq = 1, lowerBound = 0, upperBound = 600000, fixedAmount = 0, rate = 0 }, new { seq = 2, lowerBound = 600000, fixedAmount = 0, rate = topRate } },
    };

    [Fact]
    public async Task FR_HRM_POL_04_FR_HRM_PAY_21_a_pack_installs_a_table_version_rewrites_it_while_unused_and_retires_it()
    {
        var id = NewId();
        var code = "test.pk_slab_" + Guid.NewGuid().ToString("N")[..6];
        var customer = await _h.ProvisionAsync("st" + Guid.NewGuid().ToString("N")[..4], Ct);
        var admin = await _h.UserAsync(Ct, customer, "tenant_admin");

        // The customer already has a tenant-wide version from 2030; the pack's from 2090 ends it there.
        await using (var c = await _h.OwnerAsync(customer, Ct))
        {
            await AccessHarness.ExecAsync(c, """
                insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
                values (gen_random_uuid(), $1, null, 'tenant', 'slab', '{"en": "TEST ONLY earlier"}'::jsonb, '2030-07-01', now(), gen_random_uuid(), now(), gen_random_uuid())
                """, Ct, code);
        }

        var key = code + "/2090-07-01";
        await PublishAsync(fx, id, "1.0.0", [new TestObject("statutory_table", key, Slab(0.05m))]);
        var installed = await _h.PostAsync(admin, Packs + "/install", new { packId = id }, Ct, customer);
        Assert.True(installed.Status == HttpStatusCode.OK, installed.Body);
        Assert.Equal(2L, await ScalarAsync<long>(customer, "select count(*) from hrm.statutory_table_rows r join hrm.statutory_tables t on t.id = r.table_id where t.code = $1 and t.source = 'pack' and t.company_id is null and t.valid_from = '2090-07-01'", code));
        Assert.Equal(new DateOnly(2090, 7, 1), await ScalarAsync<DateOnly>(customer, "select valid_to from hrm.statutory_tables where code = $1 and source = 'tenant'", code));
        Assert.Equal(1L, await ScalarAsync<long>(customer, "select count(*) from aud.change_log l join hrm.statutory_tables t on t.id = l.entity_id where t.code = $1 and t.source = 'tenant' and l.action = 'update'", code)); // the ending is in the change log (review S1.36b finding 4)

        // The staged 1.0.1 changes the top rate (TEST 0.05 to 0.07): the impact names the version; nothing is written until the upgrade.
        await PublishAsync(fx, id, "1.0.1", [new TestObject("statutory_table", key, Slab(0.07m))]);
        var impact = await _h.GetAsync(admin, $"{Packs}/{id}/impact?objectType=statutory_table", Ct, customer);
        Assert.True(impact.Status == HttpStatusCode.OK, impact.Body);
        Assert.Contains(impact.Json.GetProperty("items").EnumerateArray(), i => i.GetProperty("key").GetString() == key);
        Assert.Equal(0.05m, await ScalarAsync<decimal>(customer, "select r.rate from hrm.statutory_table_rows r join hrm.statutory_tables t on t.id = r.table_id where t.code = $1 and t.source = 'pack' and r.seq = 2", code));
        var upgraded = await _h.PostAsync(admin, $"{Packs}/{id}/upgrade", new { version = "1.0.1" }, Ct, customer);
        Assert.True(upgraded.Status == HttpStatusCode.OK, upgraded.Body);
        Assert.Equal(0.07m, await ScalarAsync<decimal>(customer, "select r.rate from hrm.statutory_table_rows r join hrm.statutory_tables t on t.id = r.table_id where t.code = $1 and t.source = 'pack' and r.seq = 2", code));

        // 1.0.2 drops it: the unused version is deleted and the earlier one runs on again.
        await PublishAsync(fx, id, "1.0.2", [new TestObject("statutory_table", "test.other_" + Guid.NewGuid().ToString("N")[..6] + "/2091-01-01", Slab(0.01m))]);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, $"{Packs}/{id}/upgrade", new { version = "1.0.2" }, Ct, customer)).Status);
        Assert.Equal(0L, await ScalarAsync<long>(customer, "select count(*) from hrm.statutory_tables where code = $1 and source = 'pack'", code));
        Assert.Equal(0L, await ScalarAsync<long>(customer, "select count(*) from hrm.statutory_tables where code = $1 and valid_to is not null", code));
    }

    [Fact]
    public async Task FR_XM_05_a_pack_never_rewrites_a_version_in_force()
    {
        var id = NewId();
        var code = "test.pk_fixed_" + Guid.NewGuid().ToString("N")[..6];
        var customer = await _h.ProvisionAsync("sf" + Guid.NewGuid().ToString("N")[..4], Ct);
        var admin = await _h.UserAsync(Ct, customer, "tenant_admin");
        var key = code + "/2020-07-01"; // in force since 2020 (TEST date): fixed at once
        await PublishAsync(fx, id, "1.0.0", [new TestObject("statutory_table", key, Slab(0.05m))]);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, Packs + "/install", new { packId = id }, Ct, customer)).Status);
        await PublishAsync(fx, id, "1.0.1", [new TestObject("statutory_table", key, Slab(0.09m))]);
        var refused = await _h.PostAsync(admin, $"{Packs}/{id}/upgrade", new { version = "1.0.1" }, Ct, customer);
        Assert.NotEqual(HttpStatusCode.OK, refused.Status);
        Assert.Contains("errors.hrm.tax.table_fixed", refused.Body, StringComparison.Ordinal);
        Assert.Equal(0.05m, await ScalarAsync<decimal>(customer, "select r.rate from hrm.statutory_table_rows r join hrm.statutory_tables t on t.id = r.table_id where t.code = $1 and r.seq = 2", code));
    }

    [Fact]
    public async Task G24_FR_HRM_PAY_17_FR_HRM_POL_04_a_pack_with_a_gap_or_a_rate_above_one_says_so_in_the_preview_and_to_the_approver_and_one_with_overlapping_bands_is_refused()
    {
        var id = NewId();
        var code = "test.pk_look_" + Guid.NewGuid().ToString("N")[..6];
        var customer = await _h.ProvisionAsync("sl" + Guid.NewGuid().ToString("N")[..4], Ct);
        var admin = await _h.UserAsync(Ct, customer, "tenant_admin");
        var second = await _h.UserAsync(Ct, customer, "tenant_admin");
        static object Bands(decimal from, decimal rate) => new
        {
            kind = "slab", description = new { en = "TEST ONLY fictional slabs" },
            rows = new object[] { new { seq = 1, lowerBound = 0, upperBound = 600000, rate = 0 }, new { seq = 2, lowerBound = from, rate } },
        };
        var key = code + "/2090-07-01";
        await PublishAsync(fx, id, "1.0.0", [new TestObject("statutory_table", key, Bands(700000m, 5m))]);
        var impact = await _h.GetAsync(admin, $"{Packs}/{id}/impact", Ct, customer);
        Assert.True(impact.Status == HttpStatusCode.OK, impact.Body);
        Assert.Equal([("hrm.tax.table_warning.gap", "600000 – 700000"), ("hrm.tax.table_warning.rate_above_one", "2: 500%")],
            impact.Json.GetProperty("items").EnumerateArray().Single().GetProperty("warnings").EnumerateArray().Select(w => (w.GetProperty("textKey").GetString(), w.GetProperty("value").GetString())));

        await using (var c = await _h.OwnerAsync(customer, Ct))
        {
            await AccessHarness.ExecAsync(c, """
                insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
                values (gen_random_uuid(), 'cfg.packs.requires_approval', 'tenant', null, 'true', now(), $1, now(), $1)
                """, Ct, admin);
        }
        var held = await _h.PostAsync(admin, Packs + "/install", new { packId = id }, Ct, customer);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var pending = await _h.GetAsync(second, "/api/iam/maker-checker-requests/pending", Ct, customer);
        var details = pending.Json.GetProperty("toDecide").EnumerateArray().Single().GetProperty("details").EnumerateArray().Select(d => (d.GetProperty("label").GetString(), d.GetProperty("text").GetString())).ToList();
        Assert.Contains(("hrm.tax.table_warning.gap", $"{key}: 600000 – 700000"), details);
        Assert.Contains(("hrm.tax.table_warning.rate_above_one", $"{key}: 2: 500%"), details);

        // Two bands for one amount: the pack is not even built.
        await Assert.ThrowsAnyAsync<Exception>(() => PublishAsync(fx, NewId(), "1.0.0", [new TestObject("statutory_table", code + "/2091-07-01", Bands(500000m, 0.1m))]));
    }

    [Fact]
    public void FR_HRM_PAY_21_no_shipped_pack_carries_a_statutory_table_or_a_tax_rule()
    {
        // AS-4, R-235: the shipped packs carry no statutory_table object (only tests publish fictional test.* ones) until the professional validates the content.
        var root = Erp.CodeGen.RepositoryRoot.Find(AppContext.BaseDirectory);
        // The one exception is the Pakistan pack (S1.54a, product owner ruling R-460): its sourced statutory objects are checked by PakistanStatutoryPackTests.
        var files = Directory.GetFiles(Path.Combine(root, "packs"), "*.*", SearchOption.AllDirectories).Where(f => !f.Replace('\\', '/').Contains("/packs/country-pk/", StringComparison.Ordinal))
            .Where(f => f.EndsWith(".json", StringComparison.Ordinal) || f.EndsWith(".yaml", StringComparison.Ordinal)).ToList();
        Assert.All(files, f => Assert.False(Regex.IsMatch(File.ReadAllText(f), "\"statutory_table\"|\"tax_rule:"), f));
        // In a pack source the object type is the folder name (packs/<id>/objects/<type>/): no such folder either (review S1.36b finding 12).
        var folders = Directory.GetDirectories(Path.Combine(root, "packs"), "*", SearchOption.AllDirectories).Where(f => !f.Replace('\\', '/').Contains("/packs/country-pk/", StringComparison.Ordinal)).Select(Path.GetFileName).ToList();
        Assert.DoesNotContain("statutory_table", folders);
        Assert.DoesNotContain("tax_rule", folders);
    }
}
