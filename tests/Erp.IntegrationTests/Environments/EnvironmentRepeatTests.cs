using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Packs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Environments;
using Erp.Kernel.Infrastructure.ControlPlane.Masking;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Packs;
using Npgsql;

namespace Erp.IntegrationTests.Environments;

/// <summary>
/// Part G31, lines A37 and A38 (R-3501, R-3502): a test copy can be made again after it was retired, failed or cut off, and a word of a person's name that also stands in the name of a thing
/// (a bank, a company, a holiday, a place) does not stop it, while a name that really is left still does.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-KRN-TEN-05")]
public sealed class EnvironmentRepeatTests(TenancyFixture fx)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EnvironmentRequest Sandbox(string code) => new(code, "sandbox", [], "tester@qa.example.test", [], 7);

    private async Task<long> CopiesAsync(string code, string status)
    {
        await using var cp = await fx.OpenControlPlaneAsync(Ct);
        return await TenancyFixture.CountAsync(cp, "select count(*) from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id where t.code = $1 and d.env_type = 'sandbox' and d.status = $2", Ct, code, status);
    }

    private async Task<bool> DatabaseExistsAsync(string database)
    {
        await using var server = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Pooling = false }.ConnectionString);
        await server.OpenAsync(Ct);
        return await TenancyFixture.CountAsync(server, "select count(*) from pg_database where datname = $1", Ct, database) > 0;
    }

    /// <summary>Whose storage is removed: a copy's, by a name no customer can have; anything else is refused before a store is asked.</summary>
    [Fact]
    public void FR_KRN_TEN_05_G31_only_the_storage_of_a_copy_is_ever_removed()
    {
        Assert.Equal(("tenants/acme-uat/", "tenants/acme-uat/", "tenant/acme-uat/"), EnvironmentService.StorageOf("acme", "uat"));
        Assert.Throws<InvalidOperationException>(() => EnvironmentService.StorageOf("acme", "production"));
        Assert.Throws<InvalidOperationException>(() => EnvironmentService.StorageOf("acme", ""));
        Assert.ThrowsAny<ArgumentException>(() => EnvironmentService.StorageOf("", "uat"));
        Assert.ThrowsAny<ArgumentException>(() => EnvironmentService.StorageOf("acme-uat", "uat")); // no customer has a dash in the code
        Assert.ThrowsAny<ArgumentException>(() => EnvironmentService.StorageOf("..", "uat"));
    }

    /// <summary>A37: made, retired, made again; the retired row stays as history. Before, the second one failed at the first step on the key of the database name.</summary>
    [Fact]
    [Trait("Requirement", "FR-KRN-INT-08")]
    public async Task FR_KRN_TEN_05_G31_a_copy_is_made_again_after_it_was_retired_and_after_one_that_was_cut_off()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "er");
        await EnvironmentTests.LicenseAsync(fx, h.Code);
        var service = EnvironmentTests.Service(fx, h);
        var first = await service.CreateAsync(fx.Admin, Sandbox(h.Code), null, Ct);
        Assert.Equal(EnvironmentErrors.Exists, (await Assert.ThrowsAsync<EnvironmentException>(() => service.CreateAsync(fx.Admin, Sandbox(h.Code), null, Ct))).Code);

        // Its files and its secrets go with it, and nothing of the customer's or of a customer whose code begins alike does (a tester's file and secret beside the copy's own).
        var store = new Erp.Kernel.Infrastructure.Documents.LocalFolderFileStore(h.FilesRoot);
        string[] theirs = [$"tenants/{h.Code}/files/kept", $"tenants/{h.Code}x-sandbox/files/kept"];
        foreach (var key in theirs.Append($"tenants/{first.Code}/files/tester").Append($"tenants/{first.Code}/uploads/part/0"))
        {
            await store.PutAsync(key, [1, 2, 3], Ct);
            await fx.Secrets.PutAsync(key, "value", Ct);
        }

        var copyKey = await fx.Secrets.GetAsync(TenantFieldKeys.Reference(first.Code), Ct);
        Assert.NotNull(copyKey);
        await service.RetireAsync(fx.Admin, first.Code, "test over", Ct);
        Assert.False(await DatabaseExistsAsync(first.DatabaseName));
        Assert.False(Directory.Exists(Path.Combine(h.FilesRoot, "tenants", first.Code)));
        foreach (var gone in new[] { TenantFieldKeys.Reference(first.Code), TenantFileKeys.Reference(first.Code), $"tenant/{first.Code}/owner", $"tenants/{first.Code}/files/tester" })
        {
            Assert.Null(await fx.Secrets.GetAsync(gone, Ct));
        }

        foreach (var key in theirs)
        {
            Assert.True(await store.ExistsAsync(key, Ct), key);
            Assert.Equal("value", await fx.Secrets.GetAsync(key, Ct));
        }

        Assert.NotNull(await fx.Secrets.GetAsync(TenantFieldKeys.Reference(h.Code), Ct));
        Assert.NotNull(await fx.Secrets.GetAsync($"tenant/{h.Code}/owner", Ct));

        // The host stopped while the next one was being made: its row says "creating", its database holds production's values and its host name is taken.
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.tenant_databases (id, tenant_id, db_cluster_id, env_type, database_name, app_secret_ref, status, parent_tenant_database_id, outbound_allowlist, expires_at, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), tenant_id, db_cluster_id, env_type, database_name, app_secret_ref, 'creating', parent_tenant_database_id, outbound_allowlist, expires_at, now(), created_by, now(), updated_by
                from cp.tenant_databases where database_name = $1 and status = 'retired'
                """, Ct, first.DatabaseName);
            await TenancyFixture.ExecAsync(cp, """
                insert into cp.tenant_domains (id, tenant_id, host, is_primary, tenant_database_id, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), tenant_id, $2, true, id, now(), created_by, now(), updated_by from cp.tenant_databases where database_name = $1 and status = 'creating'
                """, Ct, first.DatabaseName, first.Hosts[0]);
        }

        await using (var server = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Pooling = false }.ConnectionString))
        {
            await server.OpenAsync(Ct);
            await TenancyFixture.ExecAsync(server, $"create database {first.DatabaseName}", Ct);
        }

        // While somebody is really making it, nobody else makes or removes it; the reason has a key of its own.
        await using (await EnvironmentClaim.TryAsync(fx.ConsoleOptions, first.Code, Ct))
        {
            Assert.Equal(EnvironmentErrors.Busy, (await Assert.ThrowsAsync<EnvironmentException>(() => service.CreateAsync(fx.Admin, Sandbox(h.Code), null, Ct))).Code);
            Assert.Equal(EnvironmentErrors.Busy, (await Assert.ThrowsAsync<EnvironmentException>(() => service.RetireAsync(fx.Admin, first.Code, "gone?", Ct))).Code);
            Assert.Equal(1, await CopiesAsync(h.Code, "creating"));
        }

        var again = await service.CreateAsync(fx.Admin, Sandbox(h.Code), null, Ct);
        Assert.Equal(first.Hosts, again.Hosts);
        Assert.NotEqual(copyKey, await fx.Secrets.GetAsync(TenantFieldKeys.Reference(again.Code), Ct)); // a new copy has new keys
        Assert.Empty(again.Report.Found);
        Assert.Equal((1, 2, 0), (await CopiesAsync(h.Code, "ready"), await CopiesAsync(h.Code, "retired"), await CopiesAsync(h.Code, "creating")));
        await using (var cp = await fx.OpenControlPlaneAsync(Ct))
        {
            Assert.Equal(1, await TenancyFixture.CountAsync(cp, "select count(*) from cp.platform_audit where action = 'tenant.environment.create.interrupted' and details ->> 'code' = $1", Ct, h.Code));

            // A cut-off copy can also be retired by hand.
            await TenancyFixture.ExecAsync(cp, "update cp.tenant_databases set status = 'creating' where database_name = $1 and status = 'ready'", Ct, first.DatabaseName);
        }

        await service.RetireAsync(fx.Admin, again.Code, "test over", Ct);
        Assert.Equal((0, 3), (await CopiesAsync(h.Code, "creating"), await CopiesAsync(h.Code, "retired")));
        Assert.False(await DatabaseExistsAsync(first.DatabaseName));
    }

    /// <summary>
    /// A38: the Pakistan pack is installed and there is a person for every word of every name of a thing the customer has (every bank, holiday, place, list): "Habib" of Habib Bank, "Iqbal" of
    /// Iqbal Day. The copy is made. Then one person's whole name stands where it does not belong: refused, naming table and column and never the word; put right, the copy is made.
    /// </summary>
    [Fact]
    public async Task FR_KRN_TEN_05_G31_a_word_a_person_shares_with_a_bank_or_a_holiday_is_no_finding_and_a_whole_name_left_behind_still_is()
    {
        var h = await AccessHarness.ForTenantAsync(fx, "en");
        await EnvironmentTests.LicenseAsync(fx, h.Code);
        var key = await PackTestSupport.KeyAsync(fx);
        var folder = Path.Combine(Erp.CodeGen.RepositoryRoot.Find(AppContext.BaseDirectory), "packs", "country-pk");
        await PackCatalog.PublishAsync(fx.Options.ConnectionString, fx.Admin, PackArchive.Sign(PackArchive.Build(folder, PackTestSupport.Handlers).Pack, key.KeyId, key.Key.ExportECPrivateKeyPem()), fx.Clock, Ct);
        var admin = await h.UserAsync(Ct, null, "tenant_admin");
        var installed = await h.PostAsync(admin, "/api/cfg/packs/install", new { packId = "country-pk" }, Ct);
        Assert.True(installed.Status == HttpStatusCode.OK, installed.Body);

        var hr = await h.UserAsync(Ct, null, "hr_admin");
        var company = await h.DefaultCompanyAsync(Ct);
        _ = await EnvironmentTests.SeedPersonAsync(h, hr);
        _ = await h.RowAsync("org.org_units", company, null, Ct);
        _ = await h.RowAsync("hrm.courses", company, new Dictionary<string, object?> { ["url"] = "https://learn.example.test/fire-safety" }, Ct);
        await using var owner = await h.OwnerAsync(ct: Ct);
        await TenancyFixture.ExecAsync(owner, "update org.companies set legal_name = 'Habib Rahmanpour and Sons (Private) Limited' where id = $1", Ct, company);
        await TenancyFixture.ExecAsync(owner, "update ref.holidays set name_i18n = jsonb_build_object('en', 'Iqbal Day') where id = (select id from ref.holidays order by id limit 1)", Ct);
        await TenancyFixture.ExecAsync(owner, "update iam.users set display_name = 'Payroll Manager' where id = $1", Ct, hr); // an account called after a function
        var words = new List<string>();
        await using (var command = new NpgsqlCommand("""
            select distinct initcap(w.tok) from (
                select name_i18n::text as t from ref.banks union all select name_i18n::text from ref.holidays union all select name_i18n::text from ref.countries union all select name_i18n::text from org.org_units
                union all select name_i18n::text from cfg.feature_flags union all select name_i18n::text from hrm.policies union all select pack_value::text from cfg.pack_items
                union all select legal_name from org.companies) x, regexp_split_to_table(lower(x.t), '[^[:alpha:]]+') w(tok)
            where length(w.tok) between 4 and 40 order by 1
            """, owner))
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                words.Add(reader.GetString(0));
            }
        }

        Assert.Contains("Habib", words);
        Assert.Contains("Iqbal", words);
        Assert.InRange(words.Count, 60, 1_800); // under the search's sample, so every one of them is searched for
        await TenancyFixture.ExecAsync(owner, """
            insert into hrm.persons (id, person_no, first_name, last_name, gender, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), 'G31-' || n, w, 'Rahmanpour', 'unspecified', now(), $2, now(), $2 from unnest($1::text[]) with ordinality as x(w, n)
            """, Ct, words.ToArray(), hr);

        var service = EnvironmentTests.Service(fx, h);
        var copy = await service.CreateAsync(fx.Admin, Sandbox(h.Code), null, Ct);
        Assert.True(copy.Report.SampledValues >= words.Count, $"{copy.Report.SampledValues} of {words.Count} words were searched for");
        await service.RetireAsync(fx.Admin, copy.Code, "test over", Ct);

        // What must still refuse the copy: a whole name in the name of a unit; a first name alone in a column nobody decided about; a phone number in a bank's name.
        var phone = await h.ScalarAsync<string>("select value from hrm.person_contacts where kind = 'mobile' limit 1", Ct);
        var bank = await h.ScalarAsync<Guid>("select id from ref.banks order by code limit 1", Ct);
        var bankName = await h.ScalarAsync<string>("select name_i18n::text from ref.banks where id = $1", Ct, bank);
        await TenancyFixture.ExecAsync(owner, "update org.org_units set name_i18n = name_i18n || jsonb_build_object('en', 'Office of Iqbal, Rahmanpour') where id = (select id from org.org_units order by id limit 1)", Ct);
        await TenancyFixture.ExecAsync(owner, "update hrm.courses set url = 'https://learn.example.test/iqbal/fire-safety'", Ct);
        await TenancyFixture.ExecAsync(owner, "update ref.banks set name_i18n = jsonb_build_object('en', 'Bank ' || $2::text) where id = $1", Ct, bank, phone!);
        var refused = await Assert.ThrowsAsync<MaskingRefusedException>(() => service.CreateAsync(fx.Admin, Sandbox(h.Code), null, Ct));
        Assert.True(refused.Found);
        Assert.Equal(["hrm.courses.url", "org.org_units.name_i18n", "ref.banks.name_i18n"], refused.Places.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("iqbal", refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(phone!, refused.Message, StringComparison.Ordinal);
        Assert.False(await DatabaseExistsAsync(copy.DatabaseName)); // nothing unmasked is left

        // A37 with it: after the failure and the correction the copy is made.
        await TenancyFixture.ExecAsync(owner, "update org.org_units set name_i18n = name_i18n || jsonb_build_object('en', 'Office of Iqbal') where name_i18n ->> 'en' like 'Office of Iqbal%'", Ct);
        await TenancyFixture.ExecAsync(owner, "update hrm.courses set url = 'https://learn.example.test/fire-safety'", Ct);
        await TenancyFixture.ExecAsync(owner, "update ref.banks set name_i18n = $2::jsonb where id = $1", Ct, bank, bankName!);
        var made = await service.CreateAsync(fx.Admin, Sandbox(h.Code), null, Ct);
        await service.RetireAsync(fx.Admin, made.Code, "test over", Ct);
        Assert.Equal((0, 0, 3), (await CopiesAsync(h.Code, "ready"), await CopiesAsync(h.Code, "creating"), await CopiesAsync(h.Code, "retired")));
    }
}
