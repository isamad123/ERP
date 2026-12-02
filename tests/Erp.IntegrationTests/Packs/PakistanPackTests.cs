using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.CodeGen;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Packs;
using static Erp.IntegrationTests.Packs.PackTestSupport;

namespace Erp.IntegrationTests.Packs;

/// <summary>
/// The first Pakistan pack content (slice S1.23c, Build item 13; FR-KRN-CFG-01, FR-KRN-CFG-02, FR-HRM-POL-06, FR-HRM-EMP-06, FR-KRN-LOC-06):
/// the real folder <c>packs/country-pk</c> is built, signed with the fixture's test key and installed through the real pack manager.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PakistanPackTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Packs = "/api/cfg/packs";
    private AccessHarness _h = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string Folder => Path.Combine(RepositoryRoot.Find(AppContext.BaseDirectory), "packs", "country-pk");

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await KeyAsync(fx);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static IEnumerable<(string File, JsonElement Root)> Objects() =>
        Directory.EnumerateFiles(Path.Combine(Folder, "objects"), "*.json", SearchOption.AllDirectories)
            .Select(f => (f, JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone()));

    // The content of 1.0.0 (S1.23c): the statutory draft of 1.1.0 (S1.54a) has its own tests, PakistanStatutoryPackTests.
    private static readonly string[] StatutoryTypes = ["statutory_table", "policy"];

    private static IEnumerable<(string File, JsonElement Root)> FirstContent() => Objects().Where(o => !StatutoryTypes.Contains(o.Root.GetProperty("type").GetString()));

    [Fact]
    public void FR_KRN_CFG_01_every_object_names_its_source_and_says_verify_and_no_statutory_type_is_present()
    {
        var all = Objects().ToList();
        Assert.True(all.Count > 40);
        var first = FirstContent().ToList();
        foreach (var (file, root) in all)
        {
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("source").GetString()), file);
            Assert.Equal("verify before go-live", root.GetProperty("verify").GetString());
        }

        // AS-4 / R-002: the first content has only these types; statutory content is only the sourced tables and policies of 1.1.0 (product owner ruling, R-460, S1.54a).
        string[] allowed = ["setting", "option_list", "option_list_item", "holiday_calendar", "holiday", "bank"];
        Assert.All(first, o => Assert.Contains(o.Root.GetProperty("type").GetString(), allowed));
        Assert.All(all.Where(o => StatutoryTypes.Contains(o.Root.GetProperty("type").GetString())), o => Assert.Contains("sheet '", o.Root.GetProperty("source").GetString(), StringComparison.Ordinal));
        Assert.Equal(all.Count, first.Count + all.Count(o => StatutoryTypes.Contains(o.Root.GetProperty("type").GetString())));
        // Every holiday is tentative: the 2027 circular was not published when the pack was written.
        Assert.All(all.Where(o => o.Root.GetProperty("type").GetString() == "holiday"), o => Assert.True(o.Root.GetProperty("value").GetProperty("tentative").GetBoolean()));
        // The only setting is the time zone.
        Assert.Equal(["org.time_zone"], all.Where(o => o.Root.GetProperty("type").GetString() == "setting").Select(o => o.Root.GetProperty("key").GetString()!).ToArray());
    }

    [Fact]
    public async Task FR_KRN_CFG_01_FR_KRN_CFG_02_FR_HRM_EMP_06_FR_KRN_LOC_06_the_pack_builds_signs_installs_and_keeps_customer_changes_on_upgrade()
    {
        var (manifest, built) = PackArchive.Build(Folder, Handlers);
        Assert.Equal("1.1.0", manifest.Version);
        var signed = PackArchive.Sign(built, (await KeyAsync(fx)).KeyId, (await KeyAsync(fx)).Key.ExportECPrivateKeyPem());
        await PackCatalog.PublishAsync(fx.Options.ConnectionString, fx.Admin, signed, fx.Clock, Ct);

        var code = await _h.ProvisionAsync("pk" + Guid.NewGuid().ToString("N")[..4], Ct);
        var admin = await _h.UserAsync(Ct, code, "tenant_admin");
        var installed = await _h.PostAsync(admin, Packs + "/install", new { packId = "country-pk" }, Ct, code);
        Assert.True(installed.Status == HttpStatusCode.OK, installed.Body);
        var companies = await AccessHarness.ScalarAsync<long>(await _h.OwnerAsync(code, Ct), "select count(*) from org.companies where not is_deleted and btrim(country_code) = 'PK'", Ct);
        var policies = Objects().Count(o => o.Root.GetProperty("type").GetString() == "policy");
        var total = Objects().Count() - policies + (policies * (int)companies); // a policy is made for every company of the pack's country
        Assert.Equal(total, installed.Json.GetProperty("result").GetProperty("added").GetInt32());

        await using (var c = await _h.OwnerAsync(code, Ct))
        {
            Assert.Equal(20, await AccessHarness.ScalarAsync<long>(c, "select count(*) from ref.banks where country_code = 'PK'", Ct));
            Assert.Equal(7, await AccessHarness.ScalarAsync<long>(c, "select count(*) from cfg.option_list_items i join cfg.option_lists l on l.id = i.list_id where l.code = 'pk.provinces'", Ct));
            Assert.Equal(15, await AccessHarness.ScalarAsync<long>(c, "select count(*) from ref.holidays h join ref.calendars k on k.id = h.calendar_id where k.code = 'pk-federal' and h.is_tentative", Ct));
            Assert.Equal(3, await AccessHarness.ScalarAsync<long>(c, "select count(*) from cfg.option_list_items i join cfg.option_lists l on l.id = i.list_id where l.code = 'hrm.document_types' and i.code in ('cnic', 'nicop', 'domicile')", Ct));
            Assert.Equal("\"Asia/Karachi\"", await AccessHarness.ScalarAsync<string>(c, "select value::text from cfg.setting_values where setting_key = 'org.time_zone' and layer = 'pack'", Ct));
        }

        // A second install is refused (idempotent); the customer renames a bank-independent item and the 1.1.1 upgrade keeps it.
        var again = await _h.PostAsync(admin, Packs + "/install", new { packId = "country-pk" }, Ct, code);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        var lists = await _h.GetAsync(admin, "/api/cfg/option-lists", Ct, code);
        var list = lists.Json.GetProperty("items").EnumerateArray().Single(l => l.GetProperty("code").GetString() == "pk.provinces");
        var detail = await _h.GetAsync(admin, "/api/cfg/option-lists/" + list.GetProperty("id").GetGuid(), Ct, code);
        var kp = detail.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "kp");
        var renamed = await _h.PutAsync(admin, $"/api/cfg/option-lists/{list.GetProperty("id").GetGuid()}/items/{kp.GetProperty("id").GetGuid()}",
            new { label = new { en = "KPK", ur = "خیبر پختونخوا" }, rowVersion = kp.GetProperty("rowVersion").GetInt64() }, Ct, code);
        Assert.True(renamed.Status == HttpStatusCode.OK, renamed.Body);

        var copy = fx.TempFile("country-pk-101");
        CopyDirectory(Folder, copy);
        File.WriteAllText(Path.Combine(copy, "pack.json"), File.ReadAllText(Path.Combine(copy, "pack.json")).Replace("\"1.1.0\"", "\"1.1.1\"", StringComparison.Ordinal));
        var kpFile = Directory.EnumerateFiles(Path.Combine(copy, "objects", "option_list_item"), "pk.provinces__kp.json").Single();
        File.WriteAllText(kpFile, File.ReadAllText(kpFile).Replace("\"Khyber Pakhtunkhwa\"", "\"Khyber Pakhtunkhwa (KP)\"", StringComparison.Ordinal));
        await PackCatalog.PublishAsync(fx.Options.ConnectionString, fx.Admin, await SignedAsync(fx, copy), fx.Clock, Ct);
        var upgraded = await _h.PostAsync(admin, $"{Packs}/country-pk/upgrade", new { version = "1.1.1" }, Ct, code);
        Assert.True(upgraded.Status == HttpStatusCode.OK, upgraded.Body);
        Assert.Equal(1, upgraded.Json.GetProperty("result").GetProperty("kept").GetInt32());
        await using var c2 = await _h.OwnerAsync(code, Ct);
        Assert.Equal("KPK", await AccessHarness.ScalarAsync<string>(c2, "select i.label_i18n->>'en' from cfg.option_list_items i join cfg.option_lists l on l.id = i.list_id where l.code = 'pk.provinces' and i.code = 'kp'", Ct));
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        }

        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("manifest.json", StringComparison.Ordinal)))
        {
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), true);
        }
    }
}
