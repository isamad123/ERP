using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Packs;
using static Erp.IntegrationTests.Packs.PackTestSupport;

namespace Erp.IntegrationTests.Packs;

/// <summary>
/// Return and register templates through a pack (slice S1.46a Build item 3, CR-102; FR-HRM-CPL-04, FR-HRM-POL-04, FR-HRM-POL-06, GHR-08): the pack object type <c>statutory_return_template</c> installs per
/// company of the pack's country, a staged release shows its impact (which templates change) before anyone upgrades, and the customer's own change of a template is kept with the pack's value offered in the
/// diff view. The test packs hold no statutory layout: the layouts are the test's own words (AS-4, R-002).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ReturnTemplatePackTests(TenancyFixture fx) : IAsyncLifetime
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

    private async Task<(string Code, Guid Admin)> CustomerAsync()
    {
        var code = await _h.ProvisionAsync("rt" + Guid.NewGuid().ToString("N")[..4], Ct);
        return (code, await _h.UserAsync(Ct, code, "tenant_admin"));
    }

    private async Task<T> ScalarAsync<T>(string code, string sql, params object[] values)
    {
        await using var c = await _h.OwnerAsync(code, Ct);
        return await AccessHarness.ScalarAsync<T>(c, sql, Ct, values);
    }

    private static object Register(string en, params string[] fields) => new
    {
        name = new { en, ur = "رجسٹر" }, kind = "register", registerKind = "muster_roll", fileType = "csv",
        layout = new { columns = fields.Select(f => new { field = f, label = new { en = f } }).ToArray() },
    };

    private static object Return(string en) => new
    {
        name = new { en, ur = "گوشوارہ" }, kind = "return", authority = "Test authority", fileType = "csv",
        layout = new { documentTemplate = "test_layout" }, fieldSources = new { source = "run_results" }, // S1.46b: a document layout code and a data source; a fictional TEST layout, not an official format
    };

    [Fact]
    public async Task S146a_FR_HRM_CPL_04_FR_HRM_POL_04_a_pack_installs_register_and_return_templates_per_company_of_its_country_and_refuses_a_bad_one()
    {
        var id = NewId();
        var (r1, r2) = ("R1_" + Code(id)[..6].ToUpperInvariant(), "R2_" + Code(id)[..6].ToUpperInvariant());
        await PublishAsync(fx, id, "1.0.0", [new TestObject("statutory_return_template", r1, Register("Muster", "employeeNo", "presentDays")), new TestObject("statutory_return_template", r2, Return("Test return"))]);
        var (customer, admin) = await CustomerAsync();
        var installed = await _h.PostAsync(admin, Packs + "/install", new { packId = id }, Ct, customer);
        Assert.True(installed.Status == HttpStatusCode.OK, installed.Body);
        var companies = await ScalarAsync<long>(customer, "select count(*) from org.companies where not is_deleted and btrim(country_code) = 'PK'");
        Assert.True(companies >= 1);
        Assert.Equal(companies * 2, installed.Json.GetProperty("result").GetProperty("added").GetInt64());
        Assert.Equal(companies, await ScalarAsync<long>(customer, "select count(*) from hrm.statutory_return_templates where source = 'pack' and kind = 'register' and code = $1 and file_type = 'csv' and register_kind = 'muster_roll' and version_no = 1", r1));
        Assert.Equal(companies, await ScalarAsync<long>(customer, "select count(*) from hrm.statutory_return_templates where source = 'pack' and kind = 'return' and code = $1 and register_kind is null and authority = 'Test authority' and field_sources is not null", r2));
        Assert.Equal(0L, await ScalarAsync<long>(customer, "select count(*) from hrm.compliance_obligations")); // a pack provides no obligation until a professional has validated it (Q5)

        // A register that names a column the catalogue does not offer cannot even be built (the same check as the customer's own template).
        var bad = Source(fx, NewId(), "1.0.0", [new TestObject("statutory_return_template", "BAD1", Register("Bad", "gross"))]);
        Assert.Throws<InvalidDataException>(() => PackArchive.Build(bad, Handlers));
        var noName = Source(fx, NewId(), "1.0.0", [new TestObject("statutory_return_template", "BAD2", new { kind = "return", fileType = "xlsx", layout = new { note = "x" } })]);
        Assert.Throws<InvalidDataException>(() => PackArchive.Build(noName, Handlers));
    }

    [Fact]
    public async Task S146a_FR_HRM_CPL_04_FR_HRM_GHR_08_FR_HRM_POL_06_a_staged_release_shows_its_impact_and_the_upgrade_keeps_the_customers_change_with_the_pack_value_offered()
    {
        var id = NewId();
        var (r1, r2, r3) = ("R1_" + Code(id)[..6].ToUpperInvariant(), "R2_" + Code(id)[..6].ToUpperInvariant(), "R3_" + Code(id)[..6].ToUpperInvariant());
        await PublishAsync(fx, id, "1.0.0", [new TestObject("statutory_return_template", r1, Register("Muster", "employeeNo", "presentDays")), new TestObject("statutory_return_template", r2, Return("Test return"))]);
        var (customer, admin) = await CustomerAsync();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(admin, Packs + "/install", new { packId = id }, Ct, customer)).Status);
        var hr = await _h.UserAsync(Ct, customer, "hr_admin");

        // The customer changes the muster template of its company (a new version of its own); the staged release 1.0.1 changes both templates, drops the return and adds a new one.
        var template = await ScalarAsync<Guid>(customer, "select id from hrm.statutory_return_templates where code = $1 and source = 'pack' limit 1", r1);
        var company = await ScalarAsync<Guid>(customer, "select company_id from hrm.statutory_return_templates where id = $1", template);
        var rowVersion = await ScalarAsync<long>(customer, "select row_version from hrm.statutory_return_templates where id = $1", template);
        var changed = await _h.PutAsync(hr, $"/api/hrm/compliance/templates/{template}", new
        {
            companyId = company, name = new { en = "Muster of the company" }, registerKind = "muster_roll", fileType = "xlsx", rowVersion,
            layout = new { columns = new[] { new { field = "employeeNo", label = new { en = "Number" } }, new { field = "absentDays", label = new { en = "Absent" } } } },
        }, Ct, customer);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        await PublishAsync(fx, id, "1.0.1", [new TestObject("statutory_return_template", r1, Register("Muster", "employeeNo", "presentDays", "lateDays")), new TestObject("statutory_return_template", r3, Return("New return"))]);

        var impact = await _h.GetAsync(admin, $"{Packs}/{id}/impact?objectType=statutory_return_template", Ct, customer);
        Assert.True(impact.Status == HttpStatusCode.OK, impact.Body);
        Assert.Equal("1.0.0", impact.Json.GetProperty("fromVersion").GetString());
        Assert.Equal("1.0.1", impact.Json.GetProperty("toVersion").GetString());
        var items = impact.Json.GetProperty("items").EnumerateArray().ToList();
        string Effect(string key, Guid? only = null) => items.First(i => i.GetProperty("key").GetString() == key && (only is null || i.GetProperty("companyId").GetGuid() == only)).GetProperty("effect").GetString()!;
        Assert.Equal("keep", Effect(r1, company)); // the customer changed it: theirs stays, the pack's value is offered
        Assert.Equal("retire", Effect(r2));
        Assert.Equal("add", Effect(r3));
        Assert.All(items, i => Assert.Equal("statutory_return_template", i.GetProperty("type").GetString()));
        Assert.Equal(items.Count, impact.Json.GetProperty("total").GetInt32());
        // Nothing was written by the preview.
        Assert.Equal(0L, await ScalarAsync<long>(customer, "select count(*) from hrm.statutory_return_templates where code = $1", r3));
        Assert.Equal(1, await ScalarAsync<int>(customer, "select version_no - 1 from hrm.statutory_return_templates where id = $1", template)); // the customer's one change

        // A person without the pack permission sees no preview; an unknown pack is refused.
        var employee = await _h.UserAsync(Ct, customer, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(employee, $"{Packs}/{id}/impact", Ct, customer)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(admin, $"{Packs}/{NewId()}/impact", Ct, customer)).Status);

        // The upgrade does what the preview said: the customer's template is kept whole, the dropped return is switched off, the new one added.
        var upgraded = await _h.PostAsync(admin, $"{Packs}/{id}/upgrade", new { }, Ct, customer);
        Assert.True(upgraded.Status == HttpStatusCode.OK, upgraded.Body);
        Assert.Equal("xlsx", await ScalarAsync<string>(customer, "select file_type from hrm.statutory_return_templates where id = $1", template));
        Assert.Equal(2, await ScalarAsync<int>(customer, "select jsonb_array_length(layout->'columns') from hrm.statutory_return_templates where id = $1", template));
        Assert.False(await ScalarAsync<bool>(customer, "select is_active from hrm.statutory_return_templates where code = $1 and company_id = $2", r2, company));
        Assert.True(await ScalarAsync<bool>(customer, "select is_active from hrm.statutory_return_templates where code = $1 and company_id = $2", r3, company));
        var diff = (await _h.GetAsync(admin, $"{Packs}/{id}/items?changed=true", Ct, customer)).Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == r1 && i.GetProperty("companyId").GetGuid() == company);
        Assert.Equal("1.0.1", diff.GetProperty("conflictVersion").GetString());
        Assert.Equal(3, diff.GetProperty("conflictValue").GetProperty("layout").GetProperty("columns").GetArrayLength());
        Assert.Equal("xlsx", diff.GetProperty("customerValue").GetProperty("fileType").GetString());

        // "Take the pack value" is the customer's choice, as an ordinary audited change of the template.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(admin, $"{Packs}/items/{diff.GetProperty("id").GetGuid()}/take-pack-value", new { }, Ct, customer)).Status); // the pack right alone is not HR's right
        var both = await _h.UserAsync(Ct, customer);
        await _h.AssignAsync(both, await _h.RoleAsync(Ct, ["cfg.installed_packs.update", "cfg.installed_packs.read", "hrm.statutory_return_templates.update"], [("*", "all")], code: customer), null, _h.Today.AddDays(-1), null, Ct, customer);
        var taken = await _h.PostAsync(both, $"{Packs}/items/{diff.GetProperty("id").GetGuid()}/take-pack-value", new { reason = "use the pack's columns" }, Ct, customer);
        Assert.True(taken.Status == HttpStatusCode.OK, taken.Body);
        Assert.Equal("csv", await ScalarAsync<string>(customer, "select file_type from hrm.statutory_return_templates where id = $1", template));
        Assert.Equal(3, await ScalarAsync<int>(customer, "select jsonb_array_length(layout->'columns') from hrm.statutory_return_templates where id = $1", template));
        Assert.Equal("pack", await ScalarAsync<string>(customer, "select source from hrm.statutory_return_templates where id = $1", template));
    }
}
